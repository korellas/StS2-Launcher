using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using SteamKit2;
using SteamKit2.CDN;

namespace STS2Mobile.Steam;

public class DownloadProgress
{
    public long TotalBytes;
    public long DownloadedBytes;
    public int TotalFiles;
    public int CompletedFiles;
    public string CurrentFile;

    public double Percentage => TotalBytes > 0 ? (double)DownloadedBytes / TotalBytes * 100.0 : 0;
}

// Downloads game files from Steam CDN using SteamKit2. Supports delta updates
// by comparing manifests, concurrent chunk downloads, and server rotation with
// retry logic. Also patches the PCK to remove the Sentry plugin (no ARM64 build).
public class DepotDownloader : IDisposable
{
    private const uint AppId = 2868840;
    private const int MaxRetries = 5;
    private const int MaxConcurrentDownloads = 8;

    // When true, PickBestBranch prefers a beta-named branch (e.g.
    // STS2's `public-beta`) over plain `public`. The user must also
    // opt into the corresponding beta in their Steam client; otherwise
    // GetManifestRequestCode returns 0 and the download fails. Set
    // from LauncherController based on the persisted launcher pref.
    public static bool PreferBeta { get; set; } = false;

    private readonly SteamConnection _connection;
    private readonly string _gameDir;
    private readonly string _stateDir;
    private readonly string _textureCacheDir;
    private readonly string _shaderWarmupMarker;
    private readonly Client _cdnClient;
    private readonly DownloadProgress _progress = new();
    private long _lastProgressMs;

    private IReadOnlyList<Server> _servers;
    private int _serverIndex;
    private readonly ConcurrentDictionary<(uint, string), string> _cdnAuthTokens = new();
    private readonly Dictionary<uint, (ulong Code, DateTime Expiry)> _manifestRequestCodes = new();
    private readonly Dictionary<
        uint,
        SteamApps.PICSProductInfoCallback.PICSProductInfo
    > _appInfoCache = new();

    public event Action<DownloadProgress> ProgressChanged;
    public event Action<string> LogMessage;

    public DepotDownloader(SteamConnection connection, string dataDir)
    {
        _connection = connection;
        _gameDir = Path.Combine(dataDir, "game");
        _stateDir = Path.Combine(dataDir, "download_state");
        _textureCacheDir = Path.Combine(dataDir, "etc2_cache");
        _shaderWarmupMarker = Path.Combine(dataDir, "shader_warmup_version");
        _cdnClient = new Client(connection.Client);
    }

    // Returns true if any depot has a newer manifest than what's cached locally.
    public async Task<bool> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        _connection.SuspendIdleTimeout();
        try
        {
            Directory.CreateDirectory(_stateDir);

            // Refresh the PICS access token before every check. Steam rotates
            // these tokens on the server side when an app publishes a new
            // build; reusing the one we got at login time makes Steam reply
            // with the cached PICS snapshot from token-issue time and the
            // new manifest is invisible to us. Free 1 RPC each check, gone.
            ulong accessToken = await RefreshAppAccessTokenAsync();

            // Force a fresh PICS read instead of accepting SteamKit2's cached
            // last-known revision: pass MetaDataOnly=false and re-request.
            var infoResult = await _connection.Apps.PICSGetProductInfo(
                new[] { new SteamApps.PICSRequest(AppId, accessToken) },
                Enumerable.Empty<SteamApps.PICSRequest>()
            );

            SteamApps.PICSProductInfoCallback.PICSProductInfo appInfo = null;
            foreach (var cb in infoResult.Results)
            {
                if (cb.Apps.TryGetValue(AppId, out var info))
                {
                    appInfo = info;
                    break;
                }
            }

            if (appInfo == null)
                throw new Exception("Failed to get app info from Steam");

            _appInfoCache[AppId] = appInfo;
            LogAvailableBranches(appInfo.KeyValues["depots"]);

            var depots = await ParseDepotsAsync(appInfo.KeyValues["depots"]);

            foreach (var (depotId, manifestId, _) in depots)
            {
                ct.ThrowIfCancellationRequested();
                var cached = LoadCachedManifestId(depotId);
                Log($"Compare depot {depotId}: cached={cached} latest={manifestId}");
                if (cached != manifestId)
                {
                    Log($"Update available: depot {depotId} manifest changed");
                    return true;
                }
            }

            Log("Game is up to date");
            return false;
        }
        finally
        {
            _connection.ResumeIdleTimeout();
        }
    }

    private async Task<ulong> RefreshAppAccessTokenAsync()
    {
        try
        {
            var tokenResult = await _connection.Apps.PICSGetAccessTokens(AppId, null);
            if (tokenResult.AppTokens.TryGetValue(AppId, out var token))
            {
                _connection.AppAccessToken = token;
                return token;
            }
        }
        catch (Exception ex)
        {
            Log($"Token refresh failed, falling back to cached token: {ex.Message}");
        }
        return _connection.AppAccessToken;
    }

    // Diagnostic: dump every branch we can see across all depots so the
    // logcat shows exactly what PICS returned. Helps debug "stuck on up to
    // date" reports without re-pushing a build.
    private void LogAvailableBranches(KeyValue depotSection)
    {
        if (depotSection == KeyValue.Invalid)
        {
            Log("PICS returned no depot section");
            return;
        }
        foreach (var depot in depotSection.Children)
        {
            if (!uint.TryParse(depot.Name, out _))
                continue;
            var manifests = depot["manifests"];
            if (manifests == KeyValue.Invalid)
                continue;
            foreach (var branch in manifests.Children)
            {
                var gid = branch["gid"]?.Value ?? "?";
                var time = branch["timeupdated"]?.Value ?? "0";
                var pwd = branch["pwdrequired"]?.Value ?? branch["password"]?.Value ?? "0";
                Log(
                    $"PICS branch: depot={depot.Name} branch={branch.Name} gid={gid} timeupdated={time} pwd={pwd}"
                );
            }
        }
    }

    public async Task DownloadAsync(CancellationToken ct = default)
    {
        _connection.SuspendIdleTimeout();
        try
        {
            Directory.CreateDirectory(_gameDir);
            Directory.CreateDirectory(_stateDir);

            Log("Fetching app info...");

            ulong accessToken = _connection.AppAccessToken;
            var infoResult = await _connection.Apps.PICSGetProductInfo(
                new[] { new SteamApps.PICSRequest(AppId, accessToken) },
                Enumerable.Empty<SteamApps.PICSRequest>()
            );

            SteamApps.PICSProductInfoCallback.PICSProductInfo appInfo = null;
            foreach (var cb in infoResult.Results)
            {
                if (cb.Apps.TryGetValue(AppId, out var info))
                {
                    appInfo = info;
                    break;
                }
            }

            if (appInfo == null)
                throw new Exception("Failed to get app info from Steam");

            _appInfoCache[AppId] = appInfo;
            var depotSection = appInfo.KeyValues["depots"];
            var depots = await ParseDepotsAsync(depotSection);
            if (depots.Count == 0)
                throw new Exception("No downloadable depots found");

            Log("Getting CDN servers...");
            var allServers = await ContentServerDirectoryService.LoadAsync(
                _connection.Configuration,
                ct
            );
            if (allServers == null || allServers.Count == 0)
                throw new Exception("No CDN servers available");

            _servers = allServers
                .Where(s => s.Type == "SteamCache" || s.Type == "CDN")
                .OrderBy(s => s.WeightedLoad)
                .ToList();

            if (_servers.Count == 0)
                _servers = allServers.ToList();

            Log($"Using {_servers.Count} CDN servers");

            foreach (var (depotId, manifestId, branch) in depots)
            {
                ct.ThrowIfCancellationRequested();
                await DownloadDepotAsync(depotId, manifestId, branch, ct);
            }

            Log("All game files downloaded!");

            // Remove Sentry plugin references (no android.arm64 build exists).
            PatchGamePck(Path.Combine(_gameDir, "SlayTheSpire2.pck"));

            // Converted textures are cached by resource path, which can stay the
            // same when a game update changes the atlas image and sprite coordinates.
            if (Directory.Exists(_textureCacheDir))
            {
                Directory.Delete(_textureCacheDir, recursive: true);
                Log("Cleared converted texture cache; restart required");
            }
            File.Delete(_shaderWarmupMarker);
        }
        finally
        {
            _connection.ResumeIdleTimeout();
        }
    }

    private async Task<List<(uint DepotId, ulong ManifestId, string Branch)>> ParseDepotsAsync(
        KeyValue depotSection
    )
    {
        var result = new List<(uint, ulong, string)>();

        foreach (var depot in depotSection.Children)
        {
            if (!uint.TryParse(depot.Name, out var depotId))
                continue;

            // Skip non-Windows depots.
            var config = depot["config"];
            if (config != KeyValue.Invalid)
            {
                var oslist = config["oslist"]?.Value;
                if (oslist != null && oslist.Length > 0 && !oslist.Contains("windows"))
                {
                    Log($"Skipping depot {depotId} (OS: {oslist})");
                    continue;
                }
            }

            var manifests = depot["manifests"];

            // Manifest may be defined under a different app via depotfromapp.
            if (manifests == KeyValue.Invalid)
            {
                var depotFromApp = depot["depotfromapp"];
                if (
                    depotFromApp != KeyValue.Invalid
                    && depotFromApp.Value != null
                    && uint.TryParse(depotFromApp.Value, out var otherAppId)
                )
                {
                    Log($"Depot {depotId} references app {otherAppId}, fetching...");
                    var otherAppInfo = await GetAppInfoAsync(otherAppId);
                    if (otherAppInfo != null)
                    {
                        var otherDepots = otherAppInfo.KeyValues["depots"];
                        var otherDepot = otherDepots[depotId.ToString()];
                        if (otherDepot != KeyValue.Invalid)
                            manifests = otherDepot["manifests"];
                    }
                }

                if (manifests == KeyValue.Invalid)
                    continue;
            }

            // Branch selection is centralized in PickBestBranch and
            // honors the user's Beta Channel toggle (DepotDownloader
            // .PreferBeta). Default is `public` (stable). Users who
            // have opted into the Steam beta can flip the launcher
            // toggle to follow `public-beta` between stable promos.
            var (selectedBranch, manifestId) = PickBestBranch(manifests);
            if (selectedBranch == null)
                continue;

            Log($"Found depot {depotId} manifest {manifestId} (branch={selectedBranch})");
            result.Add((depotId, manifestId, selectedBranch));
        }

        return result;
    }

    // Picks the best (branch name, manifest gid) pair to follow.
    //
    // Steam doesn't populate `timeupdated` for STS2 (every branch reports
    // 0), so we can't rank by recency. Behavior depends on PreferBeta:
    //
    //   PreferBeta = false (default):
    //     Always pick `public`. Safe for users who haven't opted into
    //     a beta inside the Steam client — protected branches would
    //     otherwise fail with "Ensure the account owns this app" at
    //     GetManifestRequestCode time.
    //
    //   PreferBeta = true:
    //     Prefer any beta-flavoured branch (e.g. STS2's `public-beta`)
    //     over plain `public`. If multiple beta branches exist, pick
    //     the highest `timeupdated`; on ties, the first PICS returned.
    //     If no beta-named branch is available, fall back to `public`.
    //
    // Password-gated branches are always skipped — we can't download
    // those without a password we don't have.
    private static (string Branch, ulong ManifestId) PickBestBranch(KeyValue manifests)
    {
        var candidates = new List<(string Name, ulong ManifestId, long TimeUpdated)>();

        foreach (var branch in manifests.Children)
        {
            if (string.IsNullOrEmpty(branch.Name))
                continue;

            var gidNode = branch["gid"];
            if (gidNode == KeyValue.Invalid || gidNode.Value == null)
                continue;
            if (!ulong.TryParse(gidNode.Value, out var manifestId))
                continue;

            var pwdRequired = branch["pwdrequired"]?.Value;
            if (pwdRequired != null && pwdRequired != "0")
                continue;
            if (branch["password"] != KeyValue.Invalid)
                continue;

            long timeUpdated = 0;
            var timeNode = branch["timeupdated"];
            if (timeNode != KeyValue.Invalid && timeNode.Value != null)
                long.TryParse(timeNode.Value, out timeUpdated);

            candidates.Add((branch.Name, manifestId, timeUpdated));
        }

        if (candidates.Count == 0)
            return (null, 0);

        if (PreferBeta)
        {
            var betas = candidates
                .Where(c => c.Name.IndexOf("beta", StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderByDescending(c => c.TimeUpdated)
                .ToList();
            if (betas.Count > 0)
                return (betas[0].Name, betas[0].ManifestId);
        }

        var pub = candidates.FirstOrDefault(c => c.Name == "public");
        if (pub.Name != null)
            return (pub.Name, pub.ManifestId);

        var first = candidates.OrderByDescending(c => c.TimeUpdated).First();
        return (first.Name, first.ManifestId);
    }

    private async Task<SteamApps.PICSProductInfoCallback.PICSProductInfo> GetAppInfoAsync(
        uint appId
    )
    {
        if (_appInfoCache.TryGetValue(appId, out var cached))
            return cached;

        var tokenResult = await _connection.Apps.PICSGetAccessTokens(
            new[] { appId },
            Enumerable.Empty<uint>()
        );
        ulong token = 0;
        tokenResult.AppTokens?.TryGetValue(appId, out token);

        var infoResult = await _connection.Apps.PICSGetProductInfo(
            new[] { new SteamApps.PICSRequest(appId, token) },
            Enumerable.Empty<SteamApps.PICSRequest>()
        );

        foreach (var cb in infoResult.Results)
        {
            if (cb.Apps.TryGetValue(appId, out var info))
            {
                _appInfoCache[appId] = info;
                return info;
            }
        }

        return null;
    }

    private Server GetNextServer()
    {
        var idx = Interlocked.Increment(ref _serverIndex);
        return _servers[((idx % _servers.Count) + _servers.Count) % _servers.Count];
    }

    private async Task<string> GetCdnAuthToken(uint depotId, Server server)
    {
        var key = (depotId, server.Host);
        if (_cdnAuthTokens.TryGetValue(key, out var cached))
            return cached;

        var result = await _connection.Content.GetCDNAuthToken(AppId, depotId, server.Host);
        if (result.Result == EResult.OK)
        {
            _cdnAuthTokens[key] = result.Token;
            return result.Token;
        }

        return null;
    }

    private async Task<ulong> GetManifestRequestCodeAsync(
        uint depotId,
        ulong manifestId,
        string branch
    )
    {
        if (
            _manifestRequestCodes.TryGetValue(depotId, out var cached)
            && DateTime.UtcNow < cached.Expiry
        )
        {
            return cached.Code;
        }

        var branchName = string.IsNullOrEmpty(branch) ? "public" : branch;
        var code = await _connection.Content.GetManifestRequestCode(
            depotId,
            AppId,
            manifestId,
            branchName
        );
        if (code == 0)
            throw new Exception(
                $"Couldn't access depot {depotId} on branch '{branchName}'. "
                    + "If this is the beta channel, opt in via Steam first: "
                    + "Library → Slay the Spire 2 → Properties → Betas → "
                    + "select 'public-beta' (no password). Then retry."
            );

        _manifestRequestCodes[depotId] = (code, DateTime.UtcNow.AddMinutes(5));
        return code;
    }

    private async Task DownloadDepotAsync(
        uint depotId,
        ulong manifestId,
        string branch,
        CancellationToken ct
    )
    {
        Log($"Processing depot {depotId} (branch={branch})...");

        bool isUpdate = LoadCachedManifestId(depotId) != manifestId;

        var keyResult = await _connection.Apps.GetDepotDecryptionKey(depotId, AppId);
        if (keyResult.Result != EResult.OK)
            throw new Exception($"Failed to get depot key for {depotId}: {keyResult.Result}");
        var depotKey = keyResult.DepotKey;

        var manifestRequestCode = await GetManifestRequestCodeAsync(depotId, manifestId, branch);

        Log($"Downloading manifest for depot {depotId}...");
        DepotManifest manifest = null;
        for (int attempt = 0; attempt < MaxRetries && manifest == null; attempt++)
        {
            var server = GetNextServer();
            try
            {
                manifest = await _cdnClient.DownloadManifestAsync(
                    depotId,
                    manifestId,
                    manifestRequestCode,
                    server,
                    depotKey
                );
            }
            catch (SteamKitWebRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
            {
                var token = await GetCdnAuthToken(depotId, server);
                if (token != null)
                {
                    manifest = await _cdnClient.DownloadManifestAsync(
                        depotId,
                        manifestId,
                        manifestRequestCode,
                        server,
                        depotKey,
                        cdnAuthToken: token
                    );
                }
            }
            catch (Exception ex) when (attempt < MaxRetries - 1)
            {
                Log($"Manifest download failed (attempt {attempt + 1}): {ex.Message}");
            }
        }

        if (manifest == null)
            throw new Exception(
                $"Failed to download manifest for depot {depotId} after {MaxRetries} attempts"
            );

        var oldManifest = LoadCachedManifest(depotId);

        // Clean up temp files from interrupted previous downloads.
        foreach (
            var temp in Directory.GetFiles(_gameDir, "*.downloading", SearchOption.AllDirectories)
        )
        {
            try
            {
                File.Delete(temp);
            }
            catch { }
        }

        // Determine which files need downloading: new/changed files from the
        // manifest diff, plus any existing files that fail on-disk SHA-1 verification.
        var filesToDownload = GetFilesNeedingDownload(oldManifest, manifest, isUpdate);
        var filesToDelete = GetFilesToDelete(oldManifest, manifest);

        foreach (var fileName in filesToDelete)
        {
            var path = Path.Combine(_gameDir, fileName.Replace('\\', '/'));
            if (File.Exists(path))
            {
                File.Delete(path);
                Log($"Deleted: {fileName}");
            }
        }

        _progress.TotalFiles = filesToDownload.Count;
        _progress.CompletedFiles = 0;
        _progress.TotalBytes = filesToDownload.Sum(f => (long)f.TotalSize);
        _progress.DownloadedBytes = 0;
        _progress.CurrentFile = null;
        ReportProgress(force: true);

        if (filesToDownload.Count == 0)
        {
            Log($"Depot {depotId}: already up to date");
        }
        else
        {
            Log(
                $"Downloading {filesToDownload.Count} files ({FormatSize(_progress.TotalBytes)}) with {MaxConcurrentDownloads} threads..."
            );

            using var semaphore = new SemaphoreSlim(MaxConcurrentDownloads);
            var tasks = new List<Task>();

            foreach (var file in filesToDownload)
            {
                ct.ThrowIfCancellationRequested();
                await semaphore.WaitAsync(ct);

                tasks.Add(
                    Task.Run(
                        async () =>
                        {
                            try
                            {
                                await DownloadFileAsync(file, depotId, depotKey, ct);
                                ReportProgress(fileCompleted: true);
                            }
                            finally
                            {
                                semaphore.Release();
                            }
                        },
                        ct
                    )
                );
            }

            await Task.WhenAll(tasks);
        }

        SaveManifest(depotId, manifest, manifestId);
        Log($"Depot {depotId} complete");
    }

    private async Task DownloadFileAsync(
        DepotManifest.FileData file,
        uint depotId,
        byte[] depotKey,
        CancellationToken ct
    )
    {
        var fileName = file.FileName.Replace('\\', '/');
        LogMessage?.Invoke(fileName);
        ReportProgress(fileName: fileName);

        if (file.Flags.HasFlag(EDepotFileFlag.Directory))
        {
            Directory.CreateDirectory(Path.Combine(_gameDir, fileName));
            return;
        }

        var filePath = Path.Combine(_gameDir, fileName);
        var fileDir = Path.GetDirectoryName(filePath);
        if (fileDir != null)
            Directory.CreateDirectory(fileDir);

        // Validate existing file against manifest SHA-1 hash. A size-only check
        // would miss corruption from interrupted writes (SetLength pre-allocates).
        if (File.Exists(filePath) && VerifyFileHash(filePath, file))
        {
            ReportProgress(bytes: (long)file.TotalSize);
            return;
        }

        // Write to a temp file, verify hash, then move into place. This prevents
        // a partially-written file from being mistaken as complete on retry.
        var tempPath = filePath + ".downloading";

        using (var fs = File.Create(tempPath))
        {
            byte[] buffer = Array.Empty<byte>();
            foreach (var chunk in file.Chunks.OrderBy(c => c.Offset))
            {
                ct.ThrowIfCancellationRequested();

                if (buffer.Length < chunk.UncompressedLength)
                    buffer = new byte[chunk.UncompressedLength];
                int written = 0;

                for (int attempt = 0; attempt < MaxRetries; attempt++)
                {
                    var server = GetNextServer();
                    try
                    {
                        written = await _cdnClient.DownloadDepotChunkAsync(
                            depotId,
                            chunk,
                            server,
                            buffer,
                            depotKey
                        );

                        if (!VerifyChunkHash(buffer, written, chunk))
                        {
                            if (attempt < MaxRetries - 1)
                            {
                                Log($"Chunk SHA-1 mismatch at offset {chunk.Offset}, retrying...");
                                written = 0;
                                continue;
                            }
                            throw new Exception(
                                $"Chunk SHA-1 verification failed for {fileName} "
                                    + $"at offset {chunk.Offset} after {MaxRetries} attempts"
                            );
                        }

                        break;
                    }
                    catch (SteamKitWebRequestException ex)
                        when (ex.StatusCode == HttpStatusCode.Forbidden)
                    {
                        var token = await GetCdnAuthToken(depotId, server);
                        if (token != null)
                        {
                            written = await _cdnClient.DownloadDepotChunkAsync(
                                depotId,
                                chunk,
                                server,
                                buffer,
                                depotKey,
                                cdnAuthToken: token
                            );

                            if (!VerifyChunkHash(buffer, written, chunk))
                            {
                                if (attempt < MaxRetries - 1)
                                {
                                    Log(
                                        $"Chunk SHA-1 mismatch at offset {chunk.Offset}, retrying..."
                                    );
                                    written = 0;
                                    continue;
                                }
                                throw new Exception(
                                    $"Chunk SHA-1 verification failed for {fileName} "
                                        + $"at offset {chunk.Offset} after {MaxRetries} attempts"
                                );
                            }

                            break;
                        }
                    }
                    catch (Exception ex) when (attempt < MaxRetries - 1)
                    {
                        Log($"Chunk download failed (attempt {attempt + 1}): {ex.Message}");
                    }
                }

                if (written == 0 && chunk.UncompressedLength > 0)
                    throw new Exception(
                        $"Failed to download chunk for {fileName} after {MaxRetries} attempts"
                    );

                fs.Seek((long)chunk.Offset, SeekOrigin.Begin);
                fs.Write(buffer, 0, written);

                ReportProgress(bytes: written, fileName: fileName);
            }
        }

        // Verify the completed file before committing it.
        if (!VerifyFileHash(tempPath, file))
        {
            File.Delete(tempPath);
            throw new Exception($"SHA-1 verification failed for {fileName} after download");
        }

        File.Move(tempPath, filePath, overwrite: true);
    }

    // Computes SHA-1 of a decompressed chunk and compares it to the manifest ChunkID.
    private static bool VerifyChunkHash(byte[] buffer, int length, DepotManifest.ChunkData chunk)
    {
        if (chunk.ChunkID == null || chunk.ChunkID.Length == 0)
            return true;

        var hash = System.Security.Cryptography.SHA1.HashData(buffer.AsSpan(0, length));
        return hash.AsSpan().SequenceEqual(chunk.ChunkID);
    }

    // Computes SHA-1 of a file on disk and compares it to the manifest hash.
    private static bool VerifyFileHash(string path, DepotManifest.FileData file)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length != (long)file.TotalSize)
                return false;

            using var fs = File.OpenRead(path);
            var hash = System.Security.Cryptography.SHA1.HashData(fs);
            return hash.AsSpan().SequenceEqual(file.FileHash);
        }
        catch
        {
            return false;
        }
    }

    // Builds the list of files that need downloading. For manifest changes, uses
    // the hash diff. For all files in the target manifest, verifies the on-disk
    // copy against the expected SHA-1 — catching corruption from interrupted
    // writes, disk errors, or missing files.
    private List<DepotManifest.FileData> GetFilesNeedingDownload(
        DepotManifest oldManifest,
        DepotManifest newManifest,
        bool isUpdate
    )
    {
        var oldFiles = oldManifest?.Files.ToDictionary(f => f.FileName);
        var result = new List<DepotManifest.FileData>();
        int verified = 0;
        int corrupt = 0;

        foreach (var file in newManifest.Files)
        {
            if (file.Flags.HasFlag(EDepotFileFlag.Directory))
                continue;

            // Manifest changed for this file — always re-download.
            if (isUpdate && oldFiles != null)
            {
                if (
                    !oldFiles.TryGetValue(file.FileName, out var oldFile)
                    || !file.FileHash.SequenceEqual(oldFile.FileHash)
                )
                {
                    result.Add(file);
                    continue;
                }
            }

            // Verify on-disk file matches the manifest hash.
            var filePath = Path.Combine(_gameDir, file.FileName.Replace('\\', '/'));
            if (VerifyFileHash(filePath, file))
            {
                verified++;
            }
            else
            {
                if (File.Exists(filePath))
                {
                    corrupt++;
                    Log($"File needs re-download (hash mismatch): {file.FileName}");
                }
                result.Add(file);
            }
        }

        if (verified > 0)
            Log($"Verified {verified} existing files");
        if (corrupt > 0)
            Log($"Found {corrupt} corrupt files requiring re-download");

        return result;
    }

    private static List<string> GetFilesToDelete(
        DepotManifest oldManifest,
        DepotManifest newManifest
    )
    {
        if (oldManifest == null)
            return new List<string>();

        var newFiles = new HashSet<string>(newManifest.Files.Select(f => f.FileName));
        return oldManifest
            .Files.Where(f => !newFiles.Contains(f.FileName))
            .Select(f => f.FileName)
            .ToList();
    }

    private ulong LoadCachedManifestId(uint depotId)
    {
        var path = Path.Combine(_stateDir, $"{depotId}.id");
        if (!File.Exists(path))
            return 0;

        return ulong.TryParse(File.ReadAllText(path).Trim(), out var id) ? id : 0;
    }

    private DepotManifest LoadCachedManifest(uint depotId)
    {
        var path = Path.Combine(_stateDir, $"{depotId}.manifest");
        if (!File.Exists(path))
            return null;

        try
        {
            using var fs = File.OpenRead(path);
            return DepotManifest.Deserialize(fs);
        }
        catch
        {
            return null;
        }
    }

    private void SaveManifest(uint depotId, DepotManifest manifest, ulong manifestId)
    {
        using (var fs = File.Create(Path.Combine(_stateDir, $"{depotId}.manifest")))
        {
            manifest.Serialize(fs);
        }
        File.WriteAllText(Path.Combine(_stateDir, $"{depotId}.id"), manifestId.ToString());
    }

    private void Log(string msg)
    {
        PatchHelper.Log($"[Depot] {msg}");
        LogMessage?.Invoke(msg);
    }

    private void ReportProgress(
        long bytes = 0,
        string fileName = null,
        bool fileCompleted = false,
        bool force = false
    )
    {
        // Workers share counters, but the UI reads each notification later on the main thread.
        lock (_progress)
        {
            _progress.DownloadedBytes += bytes;
            if (fileName != null)
            {
                force |= _progress.CurrentFile == null;
                _progress.CurrentFile = fileName;
            }
            if (fileCompleted)
                _progress.CompletedFiles++;

            long now = Environment.TickCount64;
            if (
                !force
                && _progress.CompletedFiles < _progress.TotalFiles
                && now - _lastProgressMs < 100
            )
                return;
            _lastProgressMs = now;
            ProgressChanged?.Invoke(
                new DownloadProgress
                {
                    TotalBytes = _progress.TotalBytes,
                    DownloadedBytes = _progress.DownloadedBytes,
                    TotalFiles = _progress.TotalFiles,
                    CompletedFiles = _progress.CompletedFiles,
                    CurrentFile = _progress.CurrentFile,
                }
            );
        }
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024 * 1024):F1} GB";
        if (bytes >= 1024L * 1024)
            return $"{bytes / (1024.0 * 1024):F1} MB";
        if (bytes >= 1024)
            return $"{bytes / 1024.0:F1} KB";
        return $"{bytes} B";
    }

    // Patches the PCK in-place to disable the Sentry autoload and GDExtension
    // entries (no android.arm64 build exists for the Sentry plugin).
    public static void PatchGamePck(string pckPath)
    {
        if (!File.Exists(pckPath))
            return;

        try
        {
            using var fs = new FileStream(pckPath, FileMode.Open, FileAccess.ReadWrite);
            using var reader = new BinaryReader(fs);

            uint magic = reader.ReadUInt32();
            if (magic != 0x43504447) // "GDPC"
                return;

            uint formatVersion = reader.ReadUInt32();
            reader.ReadUInt32(); // major
            reader.ReadUInt32(); // minor
            reader.ReadUInt32(); // patch
            uint flags = reader.ReadUInt32();
            long fileBase = reader.ReadInt64();
            long dirBase = reader.ReadInt64();
            fs.Seek(16 * 4, SeekOrigin.Current); // 16 reserved uint32s

            bool relativeOffsets = (flags & 0x02) != 0;

            fs.Position = dirBase;
            uint fileCount = reader.ReadUInt32();
            bool patched = false;

            for (uint i = 0; i < fileCount; i++)
            {
                uint pathLen = reader.ReadUInt32();
                byte[] pathBytes = reader.ReadBytes((int)pathLen);
                string path = System.Text.Encoding.UTF8.GetString(pathBytes).TrimEnd('\0');
                long offset = reader.ReadInt64();
                long size = reader.ReadInt64();
                reader.ReadBytes(16); // MD5
                reader.ReadUInt32(); // flags

                long absOffset = relativeOffsets ? fileBase + offset : offset;

                if (path == "res://project.godot")
                    patched |= PatchProjectGodot(fs, absOffset, size);
                else if (path == "res://.godot/extension_list.cfg")
                    patched |= PatchExtensionList(fs, absOffset, size);
            }

            if (patched)
                PatchHelper.Log("Patched game PCK: removed Sentry plugin references");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"PCK patching failed (non-fatal): {ex.Message}");
        }
    }

    private static bool PatchProjectGodot(FileStream fs, long offset, long size)
    {
        long savedPos = fs.Position;
        fs.Position = offset;
        var content = new byte[size];
        fs.ReadExactly(content, 0, (int)size);

        // Comment out the Sentry autoload line by replacing 'S' with ';'.
        var search = System.Text.Encoding.UTF8.GetBytes(
            "SentryInit=\"*res://addons/sentry/SentryInit.gd\""
        );
        int idx = FindBytes(content, search);
        if (idx < 0)
        {
            fs.Position = savedPos;
            return false;
        }

        content[idx] = (byte)';';
        fs.Position = offset;
        fs.Write(content, 0, content.Length);
        fs.Position = savedPos;
        return true;
    }

    private static bool PatchExtensionList(FileStream fs, long offset, long size)
    {
        long savedPos = fs.Position;
        fs.Position = offset;
        var content = new byte[size];
        fs.ReadExactly(content, 0, (int)size);

        // Overwrite the Sentry GDExtension path with spaces (same byte count).
        var search = System.Text.Encoding.UTF8.GetBytes("res://addons/sentry/sentry.gdextension");
        int idx = FindBytes(content, search);
        if (idx < 0)
        {
            fs.Position = savedPos;
            return false;
        }

        for (int i = 0; i < search.Length; i++)
            content[idx + i] = (byte)' ';

        fs.Position = offset;
        fs.Write(content, 0, content.Length);
        fs.Position = savedPos;
        return true;
    }

    private static int FindBytes(byte[] haystack, byte[] needle)
    {
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return i;
        }
        return -1;
    }

    public void Dispose()
    {
        _cdnClient?.Dispose();
    }
}

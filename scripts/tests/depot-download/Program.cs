using System.Security.Cryptography;
using HarmonyLib;
using SteamKit2;
using SteamKit2.CDN;
using STS2Mobile.Steam;

var harmony = new Harmony("depot-download-test");
harmony.Patch(
    AccessTools.Method(typeof(Client), nameof(Client.DownloadDepotChunkAsync)),
    prefix: new HarmonyMethod(typeof(FakeCdn), nameof(FakeCdn.Download))
);
using var connection = new SteamConnection("", "");
using var downloader = new DepotDownloader(connection, args[0]);
var type = typeof(DepotDownloader);
AccessTools.Field(type, "_servers").SetValue(downloader, new Server[] { null });
var progress = (DownloadProgress)AccessTools.Field(type, "_progress").GetValue(downloader);
var report = AccessTools.Method(type, "ReportProgress");
var download = AccessTools.Method(type, "DownloadFileAsync");
var notifications = new List<DownloadProgress>();
downloader.ProgressChanged += notifications.Add;
var file = new DepotManifest.FileData { FileName = "fixture.bin", Chunks = new() };
var data = new List<byte>();
foreach (int size in new[] { 4, 16, 16, 3 })
{
    var bytes = Enumerable.Repeat((byte)data.Count, size).ToArray();
    file.Chunks.Add(
        new DepotManifest.ChunkData(SHA1.HashData(bytes), 0, (ulong)data.Count, 0, (uint)size)
    );
    data.AddRange(bytes);
}
file.FileHash = SHA1.HashData(data.ToArray());
file.TotalSize = (ulong)data.Count;
progress.TotalBytes = data.Count;
progress.TotalFiles = 1;
report.Invoke(downloader, [0L, null, false, true]);
await (Task)download.Invoke(downloader, [file, 1u, Array.Empty<byte>(), CancellationToken.None]);
report.Invoke(downloader, [0L, null, true, false]);
var path = Path.Combine(args[0], "game", file.FileName);
if (!File.ReadAllBytes(path).SequenceEqual(data) || FakeCdn.Calls != file.Chunks.Count + 1)
    throw new Exception("Retry or short final chunk corrupted the file");
if (notifications[0].DownloadedBytes != 0 || notifications[^1].Percentage != 100)
    throw new Exception("Deferred progress lost its initial or final value");
Console.WriteLine("PASS corrupt chunk retry, changing chunk sizes and deferred progress");

if (notifications[1].CurrentFile != file.FileName || notifications[1].DownloadedBytes != 0)
    throw new Exception("First file was not shown before transfer");

notifications.Clear();
progress.TotalBytes = progress.TotalFiles = 4096;
progress.DownloadedBytes = progress.CompletedFiles = 0;
Parallel.For(
    0,
    progress.TotalFiles,
    i => report.Invoke(downloader, [1L, i.ToString(), true, false])
);
if (
    notifications[^1].DownloadedBytes != progress.TotalBytes
    || notifications[^1].CompletedFiles != progress.TotalFiles
)
    throw new Exception("Concurrent progress lost a completion");
Console.WriteLine(
    $"Parallel updates: {progress.TotalFiles} completions, {notifications.Count} UI notifications"
);

static class FakeCdn
{
    public static int Calls;

    public static bool Download(
        DepotManifest.ChunkData chunk,
        byte[] destination,
        ref Task<int> __result
    )
    {
        var length = (int)chunk.UncompressedLength;
        destination.AsSpan(0, length).Fill((byte)chunk.Offset);
        if (++Calls == 1)
            destination[0] ^= 1;
        __result = Task.FromResult(length);
        return false;
    }
}

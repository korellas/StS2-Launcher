using System;
using System.IO;
using System.Threading.Tasks;
using Godot;
using STS2Mobile.Patches;
using STS2Mobile.Steam;

namespace STS2Mobile.Launcher;

// Wires model events to view updates and handles the launcher UI state machine.
// All model callbacks are marshalled to the main thread before updating the view.
public class LauncherController : IDisposable
{
    private readonly LauncherModel _model;
    private readonly LauncherView _view;
    private readonly Action<Action> _runOnMainThread;
    private volatile bool _checkingForUpdates;
    private volatile bool _installingAppUpdate;
    private bool _installedByMinkStore;
    private string _pendingAppUpdateUrl;
    private string _pendingAppUpdateVersion;
    private string _downloadedApkPath;

    public LauncherController(
        LauncherModel model,
        LauncherView view,
        Action<Action> runOnMainThread
    )
    {
        _model = model;
        _view = view;
        _runOnMainThread = runOnMainThread;
    }

    public void Start()
    {
        _model.SessionStateChanged += s => _runOnMainThread(() => UpdateUI(s));
        _model.LogReceived += msg => _runOnMainThread(() => _view.AppendLog(msg));
        PatchHelper.LogEmitted += OnPatchLog;
        _model.CodeNeeded += wasIncorrect =>
            _runOnMainThread(() =>
            {
                _view.Login.Visible = false;
                _view.Code.Show(wasIncorrect);
            });
        _model.DownloadProgressChanged += p =>
            _runOnMainThread(() =>
            {
                _view.Download.SetProgress(
                    p.Percentage,
                    $"{LauncherModel.FormatSize(p.DownloadedBytes)} / {LauncherModel.FormatSize(p.TotalBytes)}",
                    p.DownloadedBytes
                );
                _view.Download.SetCurrentFile(p.CurrentFile);
                _view.AppendLog(p.CurrentFile);
            });
        _model.DownloadLogReceived += msg => _runOnMainThread(() => _view.AppendLog(msg));
        _model.DownloadCompleted += () =>
            _runOnMainThread(() =>
            {
                _view.SetStatus("Download complete! Restart to play.");
                _view.SetConsoleVisible(false);
                _view.Download.Visible = false;
                if (LauncherModel.GameFilesReady())
                {
                    _view.Actions.ShowLaunch(
                        "RESTART APP",
                        showCloudSync: false,
                        showUpdate: false
                    );
                }
                else
                    _view.Actions.ShowRetry();
            });
        _model.DownloadFailed += msg =>
            _runOnMainThread(() =>
            {
                if (msg == null)
                {
                    _view.Download.Reset();
                    return;
                }
                _view.SetStatus($"Download failed: {msg}");
                _view.Download.Reset("RETRY DOWNLOAD");
            });
        _model.DownloadCancelled += () =>
            _runOnMainThread(() =>
            {
                _view.SetStatus("Download cancelled");
                _view.Download.SetButtonDisabled(false);
            });
        _model.UpdateCheckCompleted += hasUpdate =>
            _runOnMainThread(() =>
            {
                if (hasUpdate)
                {
                    _view.CloseSettings();
                    _view.Actions.HideAll();
                    _view.Download.Visible = true;
                    _view.Download.Reset("UPDATE GAME FILES");
                    _view.SetStatus("Update available!");
                }
                else
                {
                    _view.Actions.SetUpdateButtonText(Localization.Tr("UPDATE_UP_TO_DATE"));
                }
            });
        _model.UpdateCheckFailed += msg =>
            _runOnMainThread(() =>
            {
                _view.Actions.SetUpdateButtonText("CHECK FAILED");
                _view.Actions.SetUpdateButtonDisabled(false);
                _view.AppendLog($"Update check failed: {msg}");
            });

        _view.Login.LoginRequested += OnLoginPressed;
        _view.Code.CodeSubmitted += OnCodeSubmitPressed;
        _view.Download.DownloadRequested += OnDownloadPressed;
        _view.Actions.LaunchPressed += OnLaunchPressed;
        _view.QuitRequested += OnQuitRequested;
        _view.Actions.RetryPressed += OnRetryPressed;
        _view.Actions.LocalBackupToggled += OnLocalBackupToggled;
        _view.Actions.CloudSyncToggled += OnCloudSyncToggled;
        _view.Actions.BetaChannelToggled += OnBetaChannelToggled;
        _view.Actions.FpsOverlayToggled += OnFpsOverlayToggled;
        _view.Actions.OverlayRowToggled += OnOverlayRowToggled;
        _view.Actions.CloudPushPressed += OnCloudPushPressed;
        _view.Actions.CloudPullPressed += OnCloudPullPressed;
        _view.Actions.CheckForUpdatesPressed += OnCheckForUpdatesPressed;
        _view.Actions.AppUpdatePressed += OnAppUpdatePressed;

        var localBackupPref = LauncherModel.LoadLocalBackupPref();
        _view.Actions.SetLocalBackupChecked(localBackupPref);
        CloudSyncCoordinator.LocalBackupEnabled = localBackupPref;
        if (localBackupPref)
            AppPaths.EnsureExternalDirectories();
        _view.Actions.SetCloudSyncChecked(LauncherModel.LoadCloudSyncPref());

        // Channel pref must be applied to DepotDownloader BEFORE the first
        // CheckForUpdates / Download runs — branch selection is decided in
        // PickBestBranch. We persist + reload here on every Start() so the
        // user's choice survives restarts.
        var betaPref = LauncherModel.LoadBetaChannelPref();
        _view.Actions.SetBetaChannelChecked(betaPref);
        DepotDownloader.PreferBeta = betaPref;

        var fpsOverlayPref = LauncherModel.LoadFpsOverlayPref();
        _view.Actions.SetFpsOverlayChecked(fpsOverlayPref);
        LauncherPatches.SetFpsOverlayEnabled(fpsOverlayPref);

        foreach (var row in new[] { "cpu", "gpu", "temp" })
        {
            var enabled = LauncherModel.LoadOverlayRowPref(row);
            _view.Actions.SetOverlayRowChecked(row, enabled);
            ApplyOverlayRow(row, enabled);
        }

        var result = _model.StartSession();
        HandleFastPath(result);

        // Lazy, non-blocking APK update check. Runs in the background and only
        // updates the version label — PLAY/LAUNCH is never gated on this task.
        _installedByMinkStore =
            LauncherModel.GetGodotApp()?.Call("installedByMinkStore").AsBool() == true;
        if (_installedByMinkStore)
            _view.SetVersionStatus($"v{AppUpdateChecker.GetInstalledVersion()} · Mink Store");
        else
            _ = AutoCheckAppUpdateAsync();

        // Lazy, non-blocking Steam community news fetch. Same pattern: failures
        // collapse the section to "(news unavailable)" and never block launch.
        _ = AutoFetchSteamNewsAsync();
    }

    private async Task AutoFetchSteamNewsAsync()
    {
        try
        {
            var items = await SteamNewsClient.FetchAsync();
            _runOnMainThread(() => _view.News.SetItems(items));
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[News] Steam news fetch failed: {ex.Message}");
            _runOnMainThread(() => _view.News.SetFailed());
        }
    }

    private async Task AutoCheckAppUpdateAsync()
    {
        var installed = AppUpdateChecker.GetInstalledVersion();
        _runOnMainThread(() =>
            _view.SetVersionStatus(
                installed != null ? $"v{installed} · checking updates…" : "Launcher"
            )
        );

        try
        {
            var result = await AppUpdateChecker.CheckAsync();
            _runOnMainThread(() =>
            {
                if (result.HasUpdate)
                {
                    _view.SetVersionStatus(
                        $"v{installed ?? "?"} → v{result.LatestVersion} available"
                    );
                    if (!string.IsNullOrEmpty(result.DownloadUrl))
                    {
                        _pendingAppUpdateUrl = result.DownloadUrl;
                        _pendingAppUpdateVersion = result.LatestVersion;
                        _view.Actions.ShowAppUpdate(result.LatestVersion);
                    }
                }
                else if (installed != null)
                    _view.SetVersionStatus($"v{installed} · up to date");
                else
                    _view.SetVersionStatus("Launcher");
            });
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Launcher] Auto update check failed: {ex.Message}");
            _runOnMainThread(() =>
                _view.SetVersionStatus(
                    installed != null ? $"v{installed} · update check failed" : "Launcher"
                )
            );
        }
    }

    private void HandleFastPath(FastPathResult result)
    {
        switch (result)
        {
            case FastPathResult.ReadyToLaunch:
                _view.SetStatus($"Welcome back, {_model.AccountName}");
                var text = _model.InGameMode ? "PLAY" : "RESTART APP";
                _view.Actions.ShowLaunch(text, showCloudSync: true, showUpdate: true);
                break;

            case FastPathResult.AutoConnect:
                _model.Connect();
                StartConnectionTimeout();
                break;

            case FastPathResult.ShowLogin:
                _view.SetStatus("Enter your Steam credentials");
                _view.Login.Visible = true;
                _view.Login.SetDisabled(false);
                break;
        }
    }

    private async void StartConnectionTimeout()
    {
        await Task.Delay(10000);

        if (_model.ConnectionResolved)
            return;

        var state = _model.SessionState;
        if (
            state
            is SessionState.Connecting
                or SessionState.Authenticating
                or SessionState.VerifyingOwnership
        )
        {
            if (_model.HasOwnershipMarker() && LauncherModel.GameFilesReady())
            {
                _runOnMainThread(() =>
                {
                    _view.SetStatus("No connection — saved credentials will be used");
                    _view.AppendLog("Connection timed out. Valid ownership marker found.");
                    var text = _model.InGameMode ? "PLAY" : "RESTART APP";
                    _view.Actions.ShowLaunch(text, showCloudSync: true, showUpdate: false);
                });
            }
            else
            {
                _runOnMainThread(() =>
                {
                    _view.SetStatus("Connection failed. Internet required for first launch.");
                    _view.Actions.ShowRetry();
                });
            }
        }
    }

    // Updates visible sections and status text based on session state transitions.
    private void UpdateUI(SessionState state)
    {
        if (
            _model.AwaitingCode
            && state
                is SessionState.Connecting
                    or SessionState.WaitingForCredentials
                    or SessionState.Authenticating
        )
            return;

        if (_checkingForUpdates)
            return;

        // After successful login, ignore session disconnects — cloud ops use
        // their own token-based connections, so the launcher session dropping is expected.
        if (state == SessionState.Disconnected && _model.ConnectionResolved)
            return;

        _view.HideAllSections();

        switch (state)
        {
            case SessionState.Connecting:
                _view.SetStatus("Connecting to Steam...");
                break;

            case SessionState.WaitingForCredentials:
                _view.SetStatus("Enter your Steam credentials");
                _view.Login.Visible = true;
                _view.Login.SetDisabled(false);
                break;

            case SessionState.Authenticating:
                _view.SetStatus("Authenticating...");
                break;

            case SessionState.VerifyingOwnership:
                _view.SetStatus("Verifying game ownership...");
                break;

            case SessionState.LoggedIn:
                _model.ConnectionResolved = true;
                _view.SetStatus($"Logged in as {_model.AccountName}");
                if (LauncherModel.GameFilesReady())
                {
                    var text = _model.InGameMode ? "PLAY" : "RESTART APP";
                    _view.Actions.ShowLaunch(text, showCloudSync: true, showUpdate: true);
                }
                else
                {
                    _view.Download.Visible = true;
                    _view.Download.SetButtonDisabled(false);
                }
                break;

            case SessionState.Failed:
                _model.ConnectionResolved = true;
                _view.SetStatus($"Error: {_model.FailReason}");
                _view.Login.Visible = true;
                _view.Login.SetDisabled(false);
                break;

            case SessionState.Disconnected:
                _view.SetStatus("Enter your Steam credentials");
                _view.Login.Visible = true;
                _view.Login.SetDisabled(false);
                break;
        }
    }

    private async void OnLoginPressed(string username, string password)
    {
        _view.Login.SetDisabled(true);
        _view.Login.ClearPassword();
        await _model.LoginAsync(username, password);
    }

    private void OnCodeSubmitPressed(string code)
    {
        _view.SetStatus("Verifying code...");
        _model.SubmitCode(code);
    }

    private async void OnDownloadPressed()
    {
        _view.SetConsoleVisible(true);
        _view.Download.ShowProgress("Connecting to Steam...");
        await _model.StartDownloadAsync();
    }

    private async void OnCheckForUpdatesPressed()
    {
        _checkingForUpdates = true;
        _view.Actions.SetUpdateButtonDisabled(true);
        _view.Actions.SetUpdateButtonText("Checking...");

        // Check for launcher (APK) updates from GitHub in parallel with game file updates.
        var appUpdateTask = _installedByMinkStore ? Task.CompletedTask : CheckAppUpdateAsync();
        await _model.CheckForUpdatesAsync();
        await appUpdateTask;

        _checkingForUpdates = false;
    }

    private async void OnAppUpdatePressed()
    {
        if (_installingAppUpdate)
            return;

        // Second tap when the APK is already on disk: hand to PackageInstaller
        // without re-downloading.
        if (!string.IsNullOrEmpty(_downloadedApkPath) && File.Exists(_downloadedApkPath))
        {
            HandOffToInstaller(_downloadedApkPath);
            return;
        }

        if (string.IsNullOrEmpty(_pendingAppUpdateUrl))
        {
            _view.AppendLog("No pending update URL; re-run the check.");
            return;
        }

        if (!AppUpdateInstaller.CanInstallPackages())
        {
            _view.AppendLog("This app isn't allowed to install packages. Opening settings...");
            _view.Actions.SetAppUpdatePermissionNeeded();
            AppUpdateInstaller.RequestInstallPermission();
            return;
        }

        _installingAppUpdate = true;
        _view.Actions.SetAppUpdateProgress(0);

        try
        {
            var progress = new Progress<double>(f =>
                _runOnMainThread(() => _view.Actions.SetAppUpdateProgress(f))
            );
            var apkPath = await AppUpdateInstaller.DownloadApkAsync(
                _pendingAppUpdateUrl,
                _pendingAppUpdateVersion,
                progress
            );
            _downloadedApkPath = apkPath;
            _runOnMainThread(() =>
            {
                _view.AppendLog($"Launcher APK ready at {apkPath}");
                _view.Actions.SetAppUpdateReadyToInstall();
            });
            HandOffToInstaller(apkPath);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Update] Download failed: {ex.Message}");
            _runOnMainThread(() =>
            {
                _view.AppendLog($"Launcher update download failed: {ex.Message}");
                _view.Actions.SetAppUpdateFailed();
            });
        }
        finally
        {
            _installingAppUpdate = false;
        }
    }

    private void HandOffToInstaller(string apkPath)
    {
        if (!AppUpdateInstaller.LaunchInstaller(apkPath))
        {
            _view.AppendLog("Failed to launch installer — tap again or update from GitHub.");
            _view.Actions.SetAppUpdateFailed();
        }
    }

    private static readonly Color YellowLog = new(1f, 0.85f, 0.2f);

    private async Task CheckAppUpdateAsync()
    {
        try
        {
            var result = await AppUpdateChecker.CheckAsync();
            if (!result.HasUpdate)
            {
                _runOnMainThread(() => _view.AppendLog("Launcher is up to date"));
            }
            else
            {
                _runOnMainThread(() =>
                {
                    _view.AppendColoredLog(
                        $"Launcher update available: v{result.LatestVersion} — "
                            + "download at https://github.com/korellas/StS2-Launcher/releases/latest",
                        YellowLog
                    );
                    _view.SetStatus(
                        $"Launcher update available! Visit GitHub to download v{result.LatestVersion}"
                    );
                });
            }
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Launcher] App update check failed: {ex.Message}");
        }
    }

    private void OnLocalBackupToggled(bool pressed)
    {
        if (pressed && !AppPaths.HasStoragePermission())
            AppPaths.RequestStoragePermission();

        if (pressed)
            AppPaths.EnsureExternalDirectories();

        LauncherModel.SaveLocalBackupPref(pressed);
        CloudSyncCoordinator.LocalBackupEnabled = pressed;
    }

    private void OnCloudSyncToggled(bool pressed)
    {
        LauncherModel.SaveCloudSyncPref(pressed);
        LauncherPatches.CloudSyncEnabled = pressed;
    }

    private void OnOverlayRowToggled(string row, bool pressed)
    {
        LauncherModel.SaveOverlayRowPref(row, pressed);
        ApplyOverlayRow(row, pressed);
    }

    private static void ApplyOverlayRow(string row, bool enabled)
    {
        switch (row)
        {
            case "cpu":
                LauncherPatches.OverlayShowCpu = enabled;
                break;
            case "gpu":
                LauncherPatches.OverlayShowGpu = enabled;
                break;
            case "temp":
                LauncherPatches.OverlayShowTemp = enabled;
                break;
        }
    }

    private void OnFpsOverlayToggled(bool pressed)
    {
        LauncherModel.SaveFpsOverlayPref(pressed);
        LauncherPatches.SetFpsOverlayEnabled(pressed);
    }

    private void OnBetaChannelToggled(bool pressed)
    {
        LauncherModel.SaveBetaChannelPref(pressed);
        DepotDownloader.PreferBeta = pressed;
        if (pressed)
        {
            _view.AppendLog(
                "Beta channel enabled — also opt into 'public-beta' in Steam (Library → "
                    + "Slay the Spire 2 → Properties → Betas) before next update."
            );
        }
        else
        {
            _view.AppendLog("Beta channel disabled — following stable (public) branch.");
        }
    }

    private void OnCloudPushPressed() =>
        RunCloudTransfer(
            "CLOUD_PUSH_CONFIRM",
            "CLOUD_PUSH_RUNNING",
            progress =>
                CloudSyncCoordinator.ManualPushAllAsync(
                    LauncherPatches.SavedAccountName,
                    LauncherPatches.SavedRefreshToken,
                    progress
                )
        );

    private void OnCloudPullPressed() =>
        RunCloudTransfer(
            "CLOUD_PULL_CONFIRM",
            "CLOUD_PULL_RUNNING",
            progress =>
                CloudSyncCoordinator.ManualPullAllAsync(
                    LauncherPatches.SavedAccountName,
                    LauncherPatches.SavedRefreshToken,
                    progress
                )
        );

    // Both transfers previously reported only into the console, which now lives
    // behind a submenu, and had no error handling: an exception skipped the
    // re-enable and left the buttons dead until the launcher restarted. Status
    // goes on screen and the buttons are restored in a finally.
    private void RunCloudTransfer(
        string confirmKey,
        string runningKey,
        Func<Action<int, int>, Task<string>> transfer
    )
    {
        ShowConfirmation(
            Localization.Tr(confirmKey),
            () =>
            {
                _view.Actions.SetPushPullDisabled(true);
                _view.Actions.SetCloudStatus(Localization.Tr(runningKey));
                _view.AppendLog(Localization.Tr(runningKey));

                // "내려받는 중…" alone gave no way to tell a working transfer from a
                // stuck one, and a save set runs to hundreds of history files.
                void Progress(int done, int total)
                {
                    if (total <= 0)
                        return;
                    var text = Localization.Tr(
                        "CLOUD_PROGRESS",
                        Localization.Tr(runningKey),
                        done,
                        total,
                        done * 100 / total
                    );
                    _runOnMainThread(() => _view.Actions.SetCloudStatus(text));
                }

                Task.Run(async () =>
                {
                    string result;
                    try
                    {
                        // The counts come back rather than only landing in the log:
                        // "done" and "there was nothing in the cloud" looked
                        // identical on screen, which is exactly the question being
                        // asked when sync appears not to work.
                        var parts = (await transfer(Progress)).Split('/');
                        result = Localization.Tr("CLOUD_DONE_COUNTS", parts[0], parts[1], parts[2]);
                    }
                    catch (Exception ex)
                    {
                        // A type-load failure here names our class but not the
                        // reason, and the reason is almost always that the game
                        // added a member to one of the save-store interfaces. The
                        // requirement list goes on screen as well as into the log,
                        // because the console is hidden once the game is installed.
                        var interfaces = SaveStoreDiagnostics.DescribeInterfaces();
                        result = Localization.Tr("CLOUD_FAILED", ex.Message) + "\n\n" + interfaces;
                        PatchHelper.Log($"[Cloud] {ex}");
                        // Chunked: Android truncates a log line at 4KB and the
                        // report is longer, which cut off the probe results that
                        // are the point of it.
                        for (int i = 0; i < interfaces.Length; i += 700)
                        {
                            PatchHelper.Log(
                                $"[Cloud] ({i / 700}) "
                                    + interfaces.Substring(i, Math.Min(700, interfaces.Length - i))
                            );
                        }
                    }

                    _runOnMainThread(() =>
                    {
                        _view.AppendLog(result);
                        _view.Actions.SetCloudStatus(result);
                        _view.Actions.SetPushPullDisabled(false);
                    });
                });
            }
        );
    }

    private void ShowConfirmation(string message, Action onConfirmed)
    {
        _view.ShowConfirmation(message, onConfirmed);
    }

    private void OnRetryPressed()
    {
        var result = _model.Retry();
        HandleFastPath(result);
    }

    private void OnLaunchPressed() => _model.Launch();

    private async void OnQuitRequested()
    {
        try
        {
            if (_model.InGameMode)
                await CloudSyncCoordinator.FlushAsync();
            _runOnMainThread(() => LauncherModel.GetGodotApp()?.Call("quitApp"));
        }
        catch (TimeoutException)
        {
            _runOnMainThread(() => _view.SetStatus(Localization.Tr("QUIT_CLOUD_PENDING")));
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"[Launcher] quit failed: {ex.Message}");
        }
    }

    private void OnPatchLog(string msg)
    {
        if (msg.StartsWith("[Cloud]"))
            _runOnMainThread(() => _view.AppendLog(msg));
    }

    public void Dispose()
    {
        PatchHelper.LogEmitted -= OnPatchLog;
    }
}

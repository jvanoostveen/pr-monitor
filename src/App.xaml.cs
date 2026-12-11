using System.IO;
using System.Threading;
using System.Windows;
using PrMonitor.Services;
using PrMonitor.Settings;
using PrMonitor.ViewModels;
using PrMonitor.Views;

namespace PrMonitor;

/// <summary>
/// Application entry point. Wires services, tray icon, and windows.
/// Enforces single-instance via a named mutex.
/// </summary>
public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;
    private TrayIconManager? _trayIcon;
    private PollingService? _polling;
    private NotificationService? _notifications;
    private MainWindow? _mainWindow;
    private UpdateService? _updates;
    private DiagnosticsLogger? _logger;
    private MainViewModel? _mainVm;
    private System.Threading.Timer? _updateTimer;
    private GitHubService? _github;
    private FlakinessService? _flakinessService;
    private StatisticsService? _statisticsService;
    private PrEventService? _prEvents;
    private SettingsWindow? _settingsWindow;
    private AboutWindow? _aboutWindow;
    private StatsWindow? _statsWindow;
    private AppSettings? _settings;

    protected override async void OnStartup(StartupEventArgs e)
    {
        // The PR window is a layered window (AllowsTransparency), so WPF already rasterizes it
        // in software. Leaving the default render mode on still makes WPF spin up a D3D9 device
        // at startup, which maps the whole graphics-driver stack (~150 MB of Intel/D3D DLLs plus
        // their private heaps) into a process that never draws a single pixel on the GPU.
        // Opting out keeps that stack out of the process entirely.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        base.OnStartup(e);

        // Enable native dark-mode menus on Windows 10 1903+ / Windows 11
        EnableDarkModeForNativeMenus();

        // ── Single-instance guard ──────────────────────────────────
        _singleInstanceMutex = new Mutex(true, "PrMonitor_SingleInstance", out var createdNew);
        _ownsSingleInstanceMutex = createdNew;
        if (!createdNew)
        {
            DarkMessageBox.Show("PR Monitor is already running.", "PR Monitor",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        // ── Settings ───────────────────────────────────────────────
        var settings = AppSettings.Load();
        _settings = settings;
        _logger = new DiagnosticsLogger { VerboseLogging = settings.VerboseLogging };

        // Clean up leftover .old exe from a previous in-place update
        CleanupOldExe(_logger);

        // Auto-detect username if not cached
        _github = new GitHubService(_logger);
        if (string.IsNullOrEmpty(settings.GitHubUsername))
        {
            settings.GitHubUsername = await _github.GetCurrentUserAsync();
            settings.Save();
        }

        // Apply auto-start registry setting
        SettingsViewModel.ApplyAutoStart(settings.AutoStartWithWindows);

        // Apply compact mode resources
        ApplyCompactMode(settings.CompactMode);

        // ── Services ───────────────────────────────────────────────
        _polling = new PollingService(_github, settings, _logger);

        var prEvents = new PrEventService(settings, _logger);
        _prEvents = prEvents;
        prEvents.Subscribe(_polling);
        prEvents.ApplySettings();

        _notifications = new NotificationService(settings);
        _notifications.Initialize();
        _notifications.Subscribe(_polling);
        _polling.MentionDetected += (_, title, repo, prUrl) =>
            _notifications.NotifyWithUrl("You were mentioned", $"In {repo}: {title}", prUrl);

        var copilot = new CopilotService(_logger);
        var claude = new ClaudeCliService(_logger);
        _flakinessService = new FlakinessService(_github, copilot, claude, settings, _notifications, _logger);
        _flakinessService.Subscribe(_polling);

        // Statistics collection (event-based, only while the app runs).
        var statisticsStore = StatisticsStore.Load();
        _statisticsService = new StatisticsService(statisticsStore, settings, _logger);
        _statisticsService.Subscribe(_polling);
        _statisticsService.SubscribeFlakiness(_flakinessService);
        _statisticsService.StatsChanged += () =>
            Dispatcher.Invoke(() => _statsWindow?.RefreshData());

        _updates = new UpdateService(_logger);

        // ── View layer ─────────────────────────────────────────────
        var mainVm = new MainViewModel(settings, _notifications!, _updates, _github!, _logger);
        _mainVm = mainVm;
        mainVm.Subscribe(_polling);

        _mainWindow = new MainWindow(mainVm, settings, _github!, _notifications!, _logger);

        _trayIcon = new TrayIconManager(settings);
        _trayIcon.Subscribe(_polling);
        // The periodic trim runs a blocking gen2 collection — only while the window is hidden.
        _polling.CanTrimMemory = () => !Dispatcher.Invoke(() => _mainWindow?.IsVisible ?? false);
        mainVm.OnHiddenPrsChanged = () => _trayIcon.RefreshFromLatestSnapshot();
        _mainWindow.OpenStatisticsRequested = ShowStatsWindow;
        _mainWindow.AlwaysOnTopChanged = () => _settingsWindow?.ViewModel.NotifyAlwaysOnTopChanged();
        _trayIcon.OnOpenWindow(() =>
        {
            // With Always-on-top enabled the window is guaranteed to be visually in
            // front whenever it's visible, so a plain visibility toggle is reliable.
            // With Always-on-top disabled the window can be covered by other windows,
            // so the tray icon always brings it to the foreground instead (use the
            // window's close button to hide it in that mode).
            if (_settings!.AlwaysOnTop && _mainWindow.IsVisible)
                _mainWindow.HideToTray();
            else
                _mainWindow.BringToFront();
        });
        _trayIcon.OnWindowVisibility(() => _mainWindow.IsVisible);
        _trayIcon.OnOpenSettings(() =>
        {
            if (_settingsWindow is not null)
            {
                _settingsWindow.Activate();
                _settingsWindow.Focus();
                return;
            }

            var settingsVm = new SettingsViewModel(settings, provider =>
                (provider == AppSettings.FlakinessAiProviderClaude ? (IFlakinessAnalyzer)claude : copilot).CheckAsync(),
                prEvents.CheckAvailabilityAsync);
            var settingsWindow = new SettingsWindow(settingsVm, onSaved: () =>
            {
                // Apply new polling interval live and refresh data immediately
                _polling.UpdateInterval(settings.PollingIntervalSeconds);
                prEvents.ApplySettings();

                // Apply hidden/unhidden settings immediately to the current snapshot.
                if (_polling.LatestSnapshot is { } latest)
                    _mainVm?.RefreshFromSnapshot(latest);

                _ = _polling.RefreshAsync();
                // Sync verbose-logging flag to logger without restart
                if (_logger is not null) _logger.VerboseLogging = settings.VerboseLogging;
                // Apply always-on-top change live without restart
                _mainWindow.ApplyAlwaysOnTop(settings.AlwaysOnTop);
                // Re-apply corner snap after WPF has processed the layout change
                // caused by compact mode toggling (window height changes).
                _mainWindow.Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Loaded,
                    new System.Action(() => _mainWindow.ReapplySnapIfSnapped()));
            }, onResetStatistics: () =>
            {
                // Reset raises StatsChanged, which refreshes an open stats window.
                _statisticsService?.Reset();
            });
            settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow = settingsWindow;
            settingsWindow.Show();
        });
        _trayIcon.OnOpenAbout(() =>
        {
            if (_aboutWindow is not null)
            {
                _aboutWindow.Activate();
                _aboutWindow.Focus();
                return;
            }

            var aboutWindow = new AboutWindow(
                TrayIconManager.GetAppVersion(),
                () => _ = CheckForUpdatesManuallyAsync());
            aboutWindow.Closed += (_, _) => _aboutWindow = null;
            _aboutWindow = aboutWindow;
            aboutWindow.Show();
        });
        _trayIcon.OnOpenStatistics(ShowStatsWindow);
        _trayIcon.OnExit(() => Shutdown());

        // ── Start polling ──────────────────────────────────────────
        _polling.Start();

        if (settings.MainWindowVisible)
            _mainWindow.ShowAtTray();

        // Auto update check: first run after 30 s, then every 24 h
        _updateTimer = new System.Threading.Timer(_ => _ = RunAutoUpdateCheckAsync(), null,
            dueTime: TimeSpan.FromSeconds(30),
            period: TimeSpan.FromHours(24));

        // Show what landed if this start is the first one on a newly installed version.
        _ = ShowChangelogAfterUpdateAsync(settings);
    }

    /// <summary>
    /// Records the running version in settings and, when the previous run was on an older
    /// version (i.e. an update was installed in between), shows the changelog for everything
    /// released since then. Failures are silent: a startup dialog must never depend on the
    /// changelog being reachable.
    /// </summary>
    private async Task ShowChangelogAfterUpdateAsync(AppSettings settings)
    {
        var currentVersion = UpdateService.GetCurrentAppVersionText();
        var previousVersion = settings.LastRunVersion;

        if (!string.Equals(previousVersion, currentVersion, StringComparison.Ordinal))
        {
            settings.LastRunVersion = currentVersion;
            settings.Save();
        }

        // No recorded previous version means a first run (or the first run after this setting
        // was introduced) — there is no "since" to report.
        if (_updates is null
            || !settings.ShowChangelogAfterUpdate
            || !UpdateService.IsUpgrade(previousVersion, currentVersion))
        {
            return;
        }

        _logger?.Info($"App startup: version changed from {previousVersion} to {currentVersion}; showing changelog.");

        try
        {
            var changelog = await _updates.GetRelevantChangelogAsync(previousVersion!, currentVersion);
            if (changelog is null)
                return;

            Dispatcher.Invoke(() => ChangelogWindow.ShowForOwner(
                _mainWindow?.IsVisible == true ? _mainWindow : null,
                changelog,
                UpdateService.ChangelogFileUrl,
                titleOverride: $"Updated to v{currentVersion}",
                subtitle: $"What's new since v{previousVersion}"));
        }
        catch (Exception ex)
        {
            _logger?.Warn($"Unable to show post-update changelog. {DiagnosticsLogger.SummarizeException(ex)}");
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mainWindow?.PersistCurrentWindowState();
        _prEvents?.Dispose();
        _polling?.Dispose();
        _notifications?.Dispose();
        _trayIcon?.Dispose();
        _updateTimer?.Dispose();
        if (_singleInstanceMutex is not null)
        {
            // A second instance may never own the mutex; guard release to avoid shutdown-time crash.
            if (_ownsSingleInstanceMutex)
            {
                try
                {
                    _singleInstanceMutex.ReleaseMutex();
                }
                catch (ApplicationException ex)
                {
                    _logger?.Warn($"Mutex release skipped during shutdown because current thread did not own it. {DiagnosticsLogger.SummarizeException(ex)}");
                }
                catch (ObjectDisposedException ex)
                {
                    _logger?.Warn($"Mutex release skipped during shutdown because mutex was already disposed. {DiagnosticsLogger.SummarizeException(ex)}");
                }
            }

            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            _ownsSingleInstanceMutex = false;
        }

        base.OnExit(e);
    }

    private void ShowStatsWindow()
    {
        if (_statisticsService is null)
            return;

        if (_statsWindow is not null)
        {
            _statsWindow.RefreshData();
            _statsWindow.Activate();
            _statsWindow.Focus();
            return;
        }

        var vm = new StatsViewModel(_statisticsService.Store, _settings);
        var hasSavedPosition = _settings is { StatsWindowLeft: not null, StatsWindowTop: not null };
        var window = new StatsWindow(vm, _settings!)
        {
            Owner = _mainWindow is { IsLoaded: true, IsVisible: true } ? _mainWindow : null,
            WindowStartupLocation = hasSavedPosition
                ? WindowStartupLocation.Manual
                : _mainWindow is { IsLoaded: true, IsVisible: true }
                    ? WindowStartupLocation.CenterOwner
                    : WindowStartupLocation.CenterScreen,
        };
        window.Closed += (_, _) => _statsWindow = null;
        _statsWindow = window;
        window.Show();
    }

    private async Task RunAutoUpdateCheckAsync()
    {
        if (_updates is null || _mainVm is null)
            return;

        var result = await _updates.CheckForUpdatesAsync();
        if (result.IsUpdateAvailable
            && !string.IsNullOrWhiteSpace(result.ReleaseUrl)
            && !string.IsNullOrWhiteSpace(result.LatestVersionText))
        {
            Dispatcher.Invoke(() => _mainVm.SetUpdateAvailable(
                result.LatestVersionText!, result.ReleaseUrl!,
                result.ReleaseNotesUrl, result.ReleaseNotes, result.ZipSha256));
        }
    }

    private async Task CheckForUpdatesManuallyAsync()
    {
        if (_updates is null)
            return;

        var result = await _updates.CheckForUpdatesAsync();

        if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
        {
            _logger?.Warn($"Manual update check failed: {result.ErrorMessage}");
            DarkMessageBox.Show(
                $"Unable to check for updates right now.\n\nDetails: {result.ErrorMessage}",
                "Check for updates",
                MessageBoxButton.OK,
                MessageBoxImage.Warning,
                _mainWindow);
            return;
        }

        if (result.IsUpdateAvailable
            && !string.IsNullOrWhiteSpace(result.ReleaseUrl)
            && !string.IsNullOrWhiteSpace(result.LatestVersionText))
        {
            _mainVm?.SetUpdateAvailable(result.LatestVersionText!, result.ReleaseUrl!,
                result.ReleaseNotesUrl, result.ReleaseNotes, result.ZipSha256);

            var message =
                $"A new version of PR Monitor is available.\n\n" +
                $"Current version: {result.CurrentVersion}\n" +
                $"Latest version: {result.LatestVersionText}\n\n" +
                "Do you want to view the changelog for the versions you're missing?";

            var answer = DarkMessageBox.Show(
                message,
                "Update available",
                MessageBoxButton.YesNo,
                MessageBoxImage.Information,
                _mainWindow);

            if (answer == MessageBoxResult.Yes)
            {
                await ShowRelevantChangelogAsync(
                    result.CurrentVersion,
                    result.LatestVersionText!,
                    UpdateService.ChangelogFileUrl);
            }

            return;
        }

        DarkMessageBox.Show(
            "You're using the latest version of PR Monitor.",
            "Check for updates",
            MessageBoxButton.OK,
            MessageBoxImage.Information,
            _mainWindow);
    }


    private async Task ShowRelevantChangelogAsync(string currentVersion, string latestVersion, string? fallbackUrl)
    {
        if (_updates is null)
        {
            if (!string.IsNullOrWhiteSpace(fallbackUrl))
                Browser.OpenHttps(fallbackUrl);
            return;
        }

        try
        {
            var changelog = await _updates.GetRelevantChangelogAsync(currentVersion, latestVersion);
            if (changelog is not null)
            {
                Dispatcher.Invoke(() =>
                    ChangelogWindow.ShowForOwner(_mainWindow?.IsVisible == true ? _mainWindow : null, changelog, fallbackUrl));
                return;
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn($"Unable to show update changelog. {DiagnosticsLogger.SummarizeException(ex)}");
        }

        if (!string.IsNullOrWhiteSpace(fallbackUrl))
            Browser.OpenHttps(fallbackUrl);
    }

    // Tells Windows to render native Win32 menus (and other controls) in
    // dark mode when the system is set to dark. Uses the undocumented but
    // widely-used uxtheme export #135 (SetPreferredAppMode).
    // Values: 0 = Default, 1 = AllowDark, 2 = ForceDark, 3 = ForceLight.
    [System.Runtime.InteropServices.DllImport("uxtheme.dll", EntryPoint = "#135")]
    private static extern int SetPreferredAppMode(int mode);

    private static void EnableDarkModeForNativeMenus()
    {
        try { SetPreferredAppMode(1 /* AllowDark */); }
        catch { /* non-critical: older Windows without uxtheme #135 */ }
    }

    public static void ApplyCompactMode(bool compact)
    {
        var resources = System.Windows.Application.Current.Resources;
        if (compact)
        {
            resources["PrRowPadding"] = new System.Windows.Thickness(8, 3, 8, 3);
            resources["PrRowFontSize"] = 11.5;
            resources["PrRowRepoFontSize"] = 9.5;
        }
        else
        {
            resources["PrRowPadding"] = new System.Windows.Thickness(8, 6, 8, 6);
            resources["PrRowFontSize"] = 12.0;
            resources["PrRowRepoFontSize"] = 10.0;
        }
    }

    private static void CleanupOldExe(DiagnosticsLogger? logger)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                return;

            var oldExePath = exePath + ".old";
            if (File.Exists(oldExePath))
            {
                File.Delete(oldExePath);
                logger?.Info($"App startup: deleted leftover backup exe {oldExePath}");
            }
        }
        catch (Exception ex)
        {
            logger?.Warn($"App startup: failed to delete leftover backup exe. {DiagnosticsLogger.SummarizeException(ex)}");
        }
    }
}

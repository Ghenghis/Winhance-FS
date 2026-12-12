using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Winhance.WPF.Features.Common.Extensions.DI;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.Common.Models;
using Winhance.WPF.Features.Common.Resources.Theme;
using Winhance.WPF.Features.Common.Services;
using Winhance.WPF.Features.Common.ViewModels;
using Winhance.WPF.Features.Common.Views;
using Winhance.WPF.Features.SoftwareApps.ViewModels;
using Winhance.WPF.Features.Optimize.ViewModels;
using Winhance.WPF.Features.Optimize.Views;
using Winhance.WPF.Features.Customize.ViewModels;
using Winhance.WPF.Features.Customize.Views;
using Winhance.Infrastructure.Features.Common.Services;

namespace Winhance.WPF
{
    /// <summary>
    /// Simplified App.xaml.cs using the new composition root architecture.
    /// This class now focuses solely on application lifecycle management
    /// while delegating service configuration to the composition root.
    /// </summary>
    public partial class App : Application
    {
        private IHost? _host;
        private Features.FileManager.Services.QuickSearchHotkey? _quickSearchHotkey;
        private TrayIcon? _trayIcon;
        private BackupResult? _backupResult;
        private ScriptMigrationResult? _migrationResult;
        private Mutex? _singleInstanceMutex;

        // Plan D7: a request from Explorer's right-click menu given at start, the pipe that takes later ones, and what
        // carries them out.
        private Winhance.Core.Features.FileManager.Models.ExplorerLaunchRequest? _explorerRequest;
        private Winhance.Infrastructure.Features.FileManager.Services.ExplorerLaunchChannel? _explorerChannel;
        private Features.FileManager.Services.ExplorerLaunchDispatcher? _explorerDispatcher;
        private const string MutexName = "Winhance_SingleInstance_Mutex_{B8F3E4D1-9A7C-4F2E-8D6B-1C3A5E7F9B2D}";

        /// <summary>
        /// Gets the current service provider for dependency injection.
        /// </summary>
        public IServiceProvider ServiceProvider => _host?.Services ?? throw new InvalidOperationException("Host not initialized");

        public App()
        {
            var args = Environment.GetCommandLineArgs().Skip(1).ToArray();

            // Plans D7 and D1: the setup runs "Winhance.exe --explorer-package prepare" (and "remove" at uninstall) to
            // sign and trust the Explorer package. That is all such a run does: no window, no single-instance check.
            if (Winhance.Infrastructure.Features.FileManager.Services.ExplorerPackageSetup.RunIfAsked(args, AppContext.BaseDirectory) is { } setupCode)
            {
                Environment.Exit(setupCode);
                return;
            }

            // Plan D7: "--open", "--search-inside" or "--what-changed" and a folder, from Explorer's right-click menu.
            _explorerRequest = Winhance.Core.Features.FileManager.Models.ExplorerLaunchRequest.Parse(args);

            // DEBUG: Log constructor call with stack trace
            var stackTrace = new System.Diagnostics.StackTrace(true);
            LogStartupError($"App constructor called. Stack trace:\n{stackTrace}");

            // Check for single instance FIRST
            try
            {
                _singleInstanceMutex = new Mutex(true, MutexName, out bool createdNew);

                if (!createdNew)
                {
                    LogStartupError("Another instance of Winhance is already running");
                    if (_explorerRequest != null)
                    {
                        // Plan D7: the running instance shows the folder; this one only hands the request over.
                        var handed = Winhance.Infrastructure.Features.FileManager.Services.ExplorerLaunchChannel.Send(_explorerRequest);
                        LogStartupError(handed
                            ? "Handed the Explorer request to the running instance"
                            : "The running instance did not take the Explorer request");
                    }

                    // Try to activate the existing instance
                    ActivateExistingInstance();
                    Environment.Exit(0);
                    return;
                }

                LogStartupError("Single instance check passed - this is the first instance");
            }
            catch (Exception ex)
            {
                LogStartupError($"Error during single instance check: {ex.Message}");
                // Continue anyway if mutex check fails
            }

            // Check admin privileges AFTER single instance check
            try
            {
                var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);

                LogStartupError($"Admin check - IsAdmin: {principal.IsInRole(WindowsBuiltInRole.Administrator)}");

                if (!principal.IsInRole(WindowsBuiltInRole.Administrator))
                {
                    LogStartupError("Not admin - starting elevated process");

                    // Release mutex before relaunching
                    _singleInstanceMutex?.ReleaseMutex();
                    _singleInstanceMutex?.Dispose();
                    _singleInstanceMutex = null;

                    var startInfo = new ProcessStartInfo
                    {
                        UseShellExecute = true,
                        WorkingDirectory = Environment.CurrentDirectory,
                        Arguments = _explorerRequest?.ToCommandLine() ?? string.Empty,
                        FileName = Process.GetCurrentProcess().MainModule?.FileName ?? throw new InvalidOperationException("MainModule is null"),
                        Verb = "runas"
                    };

                    try
                    {
                        LogStartupError("About to start elevated process");
                        Process.Start(startInfo);
                        LogStartupError("Elevated process started, calling Environment.Exit(0)");
                        Environment.Exit(0); // Exit immediately
                    }
                    catch (System.ComponentModel.Win32Exception w32Ex) when (w32Ex.NativeErrorCode == 1223)
                    {
                        LogStartupError($"User cancelled UAC: {w32Ex.Message}");
                        Environment.Exit(1); // User cancelled
                    }
                    catch (Exception ex)
                    {
                        LogStartupError($"Error starting elevated process: {ex.Message}");
                        Environment.Exit(1); // Other error
                    }

                    LogStartupError("This should never be reached!");
                    return; // Should never reach here
                }
            }
            catch (Exception ex)
            {
                LogStartupError($"Error during admin check: {ex.Message}");
                // If admin check completely fails, continue (failsafe)
            }

            // Add global unhandled exception handlers
            // 2.0 (plan B11): a run that did not end normally (a crash) is noticed now; this run is marked.
            Winhance.Infrastructure.Features.Common.Services.ErrorReporter.Shared.CheckLastRun();
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            Current.DispatcherUnhandledException += OnDispatcherUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

            try
            {
                LogStartupMessage("Creating host using composition root");

                // Create host using the new composition root
                _host = CompositionRoot
                    .CreateWinhanceHost()
                    .Build();

                LogStartupMessage("Application constructor completed with new DI architecture");
            }
            catch (Exception ex)
            {
                LogStartupError("Error creating host in constructor", ex);
                _host = null!; // Ensure it's null if creation failed
                // Don't throw - let the app continue so we can see the error and shut down gracefully
            }
        }

        protected override async void OnStartup(StartupEventArgs e)
        {
            LogStartupMessage("OnStartup method beginning");
            LoadingWindow? loadingWindow = null;

            // 2.0 (plan C3): list rows read out a readable name, not their .NET type.
            Features.Common.Controls.ReadableNames.Register();

            // UI checks only (plan C4): Ctrl+Alt+Shift+L lists cut-off controls when WINHANCE_LAYOUT_AUDIT is set.
            Features.Common.Utilities.LayoutAudit.Register();

            // UI checks only (plan C14): notes every UI freeze of 100 ms or more when WINHANCE_UI_WATCHDOG is set.
            Features.Common.Utilities.UiWatchdog.Start(Dispatcher);

            try
            {
                // Defensive check - ensure host was created successfully
                if (_host == null)
                {
                    LogStartupError("Host is null - constructor may have failed");
                    Current.Shutdown();
                    return;
                }

                // Start the host and initialize services FIRST
                LogStartupMessage("Starting host with new DI architecture");
                await _host.StartAsync();
                LogStartupMessage("Host started successfully");

                // Initialize LogService after service provider is built
                await InitializeLoggingService();

                // Initialize localization service
                await InitializeLocalizationService();

                // Set application icon
                SetApplicationIcon();

                // Create and show loading window
                loadingWindow = await CreateAndShowLoadingWindow();

                // Initialize event handlers for domain events
                await InitializeEventHandlers();

                // Initialize main window and view model
                var (mainWindow, mainViewModel) = CreateMainWindow();

                // Preload application data
                await PreloadApplicationData(loadingWindow);

                // Show main window and close loading window
                ShowMainWindow(mainWindow, mainViewModel);
                CloseLoadingWindow(loadingWindow);
                loadingWindow = null;

                // Show startup notifications
                var startupNotifications = _host.Services.GetRequiredService<IStartupNotificationService>();
                if (_backupResult != null)
                    await startupNotifications.ShowBackupNotificationAsync(_backupResult);
                if (_migrationResult != null)
                    startupNotifications.ShowMigrationNotification(_migrationResult);

                // Plan D7: requests from Explorer's right-click menu, the one this start was given and later ones.
                StartExplorerChannel(mainWindow);
                if (_explorerRequest != null)
                {
                    await DispatchExplorerRequestAsync(_explorerRequest);
                }

                // Check for updates
                await CheckForUpdatesAsync(mainWindow);

                base.OnStartup(e);
                LogStartupMessage("OnStartup method completed successfully with new architecture");
            }
            catch (Exception ex)
            {
                LogStartupError("Error during startup with new DI architecture", ex);
                ShowStartupErrorMessage(ex);
                CloseLoadingWindow(loadingWindow);
                Current.Shutdown();
            }
        }

        /// <summary>How long closing waits for the background services to stop (their last saves).</summary>
        internal static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(15);

        protected override void OnExit(ExitEventArgs e)
        {
            // Set only once the background services stopped and were disposed: a shutdown that timed out or failed
            // may have left a save unfinished, so the next start must still say Winhance did not close properly.
            var clean = false;
            try
            {
                _quickSearchHotkey?.Dispose();
                _trayIcon?.Dispose();
                _explorerChannel?.Dispose();

                // Live index updates save what changed since their last save.
                try
                {
                    _host?.Services.GetService<Winhance.Core.Features.FileManager.Interfaces.INexusIndexerService>()?.StopLiveUpdates();
                    // Writes memory history samples held in memory (on battery) before the app closes.
                    _host?.Services.GetService<Winhance.Core.Features.AdvancedTools.Interfaces.IMemoryHistoryService>()?.Stop();
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
                {
                    // Nothing to save without the engine.
                }
                if (_host != null)
                {
                    // Dispose of the ThemeManager to clean up event subscriptions
                    var themeManager = _host.Services.GetService<IThemeManager>();
                    themeManager?.Dispose();

                    using (_host)
                    {
                        // OnExit must finish before WPF ends the process: an await here returned to WPF, which then
                        // ended the process mid-shutdown, so the background services' last saves, the mutex release
                        // and the clean-exit mark below never ran (every next start said "closed unexpectedly").
                        // Stop them on a worker thread, bounded, and wait here.
                        var stopped = System.Threading.Tasks.Task.Run(() => _host.StopAsync()).Wait(ShutdownLimit);
                        LogStartupMessage(stopped
                            ? "Background services stopped"
                            : $"Background services did not stop within {ShutdownLimit.TotalSeconds:0} s; closing anyway");
                        clean = stopped;
                    }
                }
                else
                {
                    LogStartupMessage("Host was null during shutdown - constructor likely failed");
                    clean = true; // nothing ran that could be cut short
                }

                // Release the single instance mutex
                if (_singleInstanceMutex != null)
                {
                    try
                    {
                        _singleInstanceMutex.ReleaseMutex();
                        _singleInstanceMutex.Dispose();
                        LogStartupMessage("Single instance mutex released");
                    }
                    catch (Exception mutexEx)
                    {
                        LogStartupError("Error releasing mutex", mutexEx);
                    }
                }
            }
            catch (Exception ex)
            {
                LogStartupError("Error during shutdown", ex);
            }
            finally
            {
                // A normal exit: the next start does not report a crash (plan B11). After a shutdown that timed out or
                // failed, the run mark stays and the next start says so.
                if (clean)
                {
                    Winhance.Infrastructure.Features.Common.Services.ErrorReporter.Shared.MarkCleanExit();
                }
                else
                {
                    LogStartupMessage("Shutdown did not finish cleanly; the next start reports it");
                }

                base.OnExit(e);
            }
        }

        #region Windows API Interop for Window Activation

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        private const int SW_RESTORE = 9;

        /// <summary>
        /// Activates an existing instance of Winhance by finding its window and bringing it to the foreground.
        /// </summary>
        private void ActivateExistingInstance()
        {
            try
            {
                var currentProcess = Process.GetCurrentProcess();
                var processes = Process.GetProcessesByName(currentProcess.ProcessName);

                foreach (var process in processes)
                {
                    // Skip the current process
                    if (process.Id == currentProcess.Id)
                        continue;

                    // Check if the process has a main window
                    if (process.MainWindowHandle != IntPtr.Zero)
                    {
                        IntPtr handle = process.MainWindowHandle;

                        // If the window is minimized, restore it
                        if (IsIconic(handle))
                        {
                            ShowWindow(handle, SW_RESTORE);
                        }

                        // Bring the window to the foreground
                        SetForegroundWindow(handle);

                        LogStartupError($"Activated existing Winhance window (PID: {process.Id})");
                        return;
                    }
                }

                LogStartupError("Could not find existing Winhance window to activate");
            }
            catch (Exception ex)
            {
                LogStartupError($"Error activating existing instance: {ex.Message}");
            }
        }

        #endregion

        #region Private Methods

        private async Task InitializeEventHandlers()
        {
            try
            {
                LogStartupMessage("Initializing domain event handlers");

                // Initialize the TooltipRefreshEventHandler by getting it from DI
                // This triggers its constructor which subscribes to SettingAppliedEvent
                var tooltipHandler = _host.Services.GetRequiredService<Infrastructure.Features.Common.EventHandlers.TooltipRefreshEventHandler>();

                LogStartupMessage("TooltipRefreshEventHandler initialized");
            }
            catch (Exception ex)
            {
                LogStartupError("Error initializing event handlers", ex);
            }
        }

        private async Task InitializeLoggingService()
        {
            try
            {
                var logService = _host.Services.GetService<ILogService>();
                var versionService = _host.Services.GetService<IWindowsVersionService>();

                if (logService is Winhance.Core.Features.Common.Services.LogService concreteLogService && versionService != null)
                {
                    concreteLogService.Initialize(versionService);
                    concreteLogService.StartLog();
                    LogStartupMessage("LogService initialized with IWindowsVersionService and logging started");
                }
            }
            catch (Exception initEx)
            {
                LogStartupError("Error initializing LogService", initEx);
            }
        }

        private async Task InitializeLocalizationService()
        {
            try
            {
                var localizationService = _host.Services.GetRequiredService<ILocalizationService>();
                var preferencesService = _host.Services.GetRequiredService<IUserPreferencesService>();

                WPF.Features.Common.Services.LocalizationManager.Instance.Initialize(localizationService);

                var savedLanguage = await preferencesService.GetPreferenceAsync("Language", "en");
                localizationService.SetLanguage(savedLanguage);

                LogStartupMessage($"Localization initialized with language: {savedLanguage}");
            }
            catch (Exception ex)
            {
                LogStartupError("Error initializing LocalizationService", ex);
            }
        }

        private void SetApplicationIcon()
        {
            try
            {
                var iconUri = new Uri("/Resources/AppIcons/winhance-rocket.ico", UriKind.Relative);
                Current.Resources["ApplicationIcon"] = new System.Windows.Media.Imaging.BitmapImage(iconUri);
                LogStartupMessage("Application icon set successfully");
            }
            catch (Exception iconEx)
            {
                LogStartupError("Failed to set application icon", iconEx);
            }
        }

        private async Task<LoadingWindow> CreateAndShowLoadingWindow()
        {
            LogStartupMessage("Creating loading window");
            var themeManager = _host.Services.GetRequiredService<IThemeManager>();
            var progressService = _host.Services.GetRequiredService<ITaskProgressService>();
            var localizationService = _host.Services.GetRequiredService<ILocalizationService>();

            // Ensure the IsDarkTheme resource is set
            Application.Current.Resources["IsDarkTheme"] = themeManager.IsDarkTheme;
            LogStartupMessage($"Set IsDarkTheme resource to {themeManager.IsDarkTheme}");

            var loadingWindow = new LoadingWindow(themeManager, progressService, localizationService);
            loadingWindow.Show();
            LogStartupMessage("Loading window shown");

            return loadingWindow;
        }

        private (MainWindow mainWindow, MainViewModel mainViewModel) CreateMainWindow()
        {
            LogStartupMessage("Getting main window and view model");
            var mainWindow = _host.Services.GetRequiredService<MainWindow>();
            var mainViewModel = _host.Services.GetRequiredService<MainViewModel>();

            mainWindow.DataContext = mainViewModel;
            Application.Current.MainWindow = mainWindow;

            LogStartupMessage("Main window and view model initialized");
            return (mainWindow, mainViewModel);
        }

        private async Task PreloadApplicationData(LoadingWindow? loadingWindow)
        {
            try
            {
                LogStartupMessage("Initializing compatible settings registry");
                var settingsRegistry = _host.Services.GetRequiredService<ICompatibleSettingsRegistry>();
                await settingsRegistry.InitializeAsync();
                LogStartupMessage("Compatible settings registry initialized");

                LogStartupMessage("Preloading global settings registry");
                var settingsPreloader = _host.Services.GetRequiredService<IGlobalSettingsPreloader>();
                await settingsPreloader.PreloadAllSettingsAsync();
                LogStartupMessage("Global settings registry preloaded");

                LogStartupMessage("Checking system backup preferences");
                var prefsService = _host.Services.GetRequiredService<IUserPreferencesService>();
                var skipBackup = await prefsService.GetPreferenceAsync("SkipSystemBackup", false);
                var registryBackupCompleted = await prefsService.GetPreferenceAsync("RegistryBackupCompleted", false);

                if (!skipBackup || !registryBackupCompleted)
                {
                    LogStartupMessage("Creating initial system backups");
                    var backupService = _host.Services.GetRequiredService<ISystemBackupService>();
                    _backupResult = await backupService.EnsureInitialBackupsAsync();
                    LogStartupMessage($"Backup operation completed. Success: {_backupResult.Success}");
                }
                else
                {
                    LogStartupMessage("System backup skipped - user has disabled this feature and registry backup is complete");
                }

                LogStartupMessage("Checking for legacy script paths");
                var migrationService = _host.Services.GetRequiredService<IScriptMigrationService>();
                _migrationResult = await migrationService.MigrateFromOldPathsAsync();

                if (_migrationResult.MigrationPerformed)
                {
                    LogStartupMessage("Script migration completed");
                }
                else
                {
                    LogStartupMessage("No script migration needed");
                }

                var mainViewModel = _host.Services.GetRequiredService<MainViewModel>();

                LogStartupMessage("Preloading SoftwareAppsViewModel data");
                var softwareAppsViewModel = _host.Services.GetRequiredService<SoftwareAppsViewModel>();

                await softwareAppsViewModel.InitializeCommand.ExecuteAsync(null);

                LogStartupMessage("SoftwareAppsViewModel fully preloaded with installation status");

                LogStartupMessage("Navigating to default view (SoftwareApps)");
                await mainViewModel.InitializeApplicationAsync();
                LogStartupMessage("Navigation completed and UI ready");
            }
            catch (Exception ex)
            {
                LogStartupError("Error preloading application data", ex);
                throw;
            }
        }

        private void ShowMainWindow(MainWindow mainWindow, MainViewModel mainViewModel)
        {
            LogStartupMessage("Initializing and showing main window");

            // Initialize window with effects and messaging
            var windowInitService = _host.Services.GetRequiredService<WindowInitializationService>();
            windowInitService.InitializeWindow(mainWindow);

            mainWindow.Show();
            LogStartupMessage("Main window shown");
            TestFaultIfAsked(mainWindow);

            // Background jobs (index checks and updates) start now, where the status strip can show them (plan C11).
            _host.Services.GetService<Winhance.Core.Features.FileManager.Interfaces.IBackgroundWork>()?.MarkAppShown();

            // A global hotkey (Ctrl+Alt+Space, or a fallback) opens quick file-name search from any app.
            _quickSearchHotkey = Features.FileManager.Services.QuickSearchHotkey.Register(
                mainWindow,
                () => new Features.FileManager.Views.QuickSearchWindow(
                    new Features.FileManager.ViewModels.QuickSearchViewModel(
                        _host.Services.GetService<Winhance.Core.Features.FileManager.Interfaces.INexusIndexerService>(),
                        _host.Services.GetService<Winhance.Core.Features.FileManager.Interfaces.ISavedSearchStore>())),
                _host.Services.GetService<ILogService>());

            // Plan G15: the tray companion (memory bar, last automatic action, pause in two clicks), unless turned off
            // on the Automatic page. It never opens a window by itself.
            StartTrayIcon(mainWindow);

            // Automatic memory cleaning (when the user turned it on) runs while the app is open, page or not.
            try
            {
                _host.Services.GetService<Features.AdvancedTools.ViewModels.MemoryCleanerViewModel>()?.StartBackground();
            }
            catch (Exception ex)
            {
                LogStartupMessage($"Memory Cleaner background start failed: {ex.Message}");
            }
        }

        private void StartTrayIcon(MainWindow mainWindow)
        {
            try
            {
                if (_host.Services.GetService<IAutomaticFeatures>() is not { } features)
                {
                    return;
                }

                var model = new TrayCompanionViewModel(
                    features,
                    openApp: () =>
                    {
                        if (mainWindow.WindowState == System.Windows.WindowState.Minimized)
                        {
                            mainWindow.WindowState = System.Windows.WindowState.Normal;
                        }

                        mainWindow.Show();
                        mainWindow.Activate();
                    },
                    exitApp: () => mainWindow.Close(),
                    work: _host.Services.GetService<Winhance.Core.Features.FileManager.Interfaces.IBackgroundWork>());
                _trayIcon = new TrayIcon(model, _host.Services.GetService<ILogService>());
            }
            catch (Exception ex)
            {
                LogStartupMessage($"Tray icon could not be started: {ex.Message}");
            }
        }

        /// <summary>Plan D7: listens for requests from Explorer's right-click menu while the app runs.</summary>
        private void StartExplorerChannel(MainWindow mainWindow)
        {
            try
            {
                var navigation = _host.Services.GetService<INavigationService>();
                _explorerDispatcher = new Features.FileManager.Services.ExplorerLaunchDispatcher(
                    page => navigation?.NavigateTo(page) ?? false,
                    () => _host.Services.GetService<Features.FileManager.ViewModels.FileManagerViewModel>(),
                    () => BringToFront(mainWindow));
                _explorerChannel = new Winhance.Infrastructure.Features.FileManager.Services.ExplorerLaunchChannel(
                    request => Dispatcher.InvokeAsync(() => DispatchExplorerRequestAsync(request)));
                _explorerChannel.Start();
            }
            catch (Exception ex)
            {
                LogStartupError("Requests from Explorer's right-click menu cannot be taken", ex);
            }
        }

        private async Task DispatchExplorerRequestAsync(Winhance.Core.Features.FileManager.Models.ExplorerLaunchRequest request)
        {
            try
            {
                var shown = _explorerDispatcher != null && await _explorerDispatcher.DispatchAsync(request);
                LogStartupMessage(shown
                    ? $"Explorer request shown: {request.Action} {request.Path}"
                    : $"Explorer request not shown (the File Manager did not open): {request.Action} {request.Path}");
            }
            catch (Exception ex)
            {
                LogStartupError($"Explorer request failed: {request.Action} {request.Path}", ex);
            }
        }

        private static void BringToFront(Window window)
        {
            if (window.WindowState == System.Windows.WindowState.Minimized)
            {
                window.WindowState = System.Windows.WindowState.Normal;
            }

            window.Show();
            window.Activate();

            // Windows lets a window come to the front only in some cases; topmost for a moment does it.
            window.Topmost = true;
            window.Topmost = false;
            window.Focus();
        }

        private static void CloseLoadingWindow(LoadingWindow? loadingWindow)
        {
            if (loadingWindow != null)
            {
                loadingWindow.Close();
                LogStartupMessage("Loading window closed");
            }
        }

        private async Task CheckForUpdatesAsync(Window ownerWindow)
        {
            try
            {
                // Plan E9: only when Settings → "Check for updates" is on (off by default: nothing is sent).
                var versionService = _host.Services.GetRequiredService<IVersionService>();
                var latestVersion = await versionService.CheckForUpdateAtStartAsync();

                if (latestVersion == null)
                {
                    LogStartupMessage("Update check at start is off (Settings > Check for updates)");
                }
                else if (latestVersion.IsUpdateAvailable)
                {
                    LogStartupMessage($"Update available: {latestVersion.Version}");
                    await ShowUpdateDialog(versionService, latestVersion);
                }
                else
                {
                    LogStartupMessage("No updates available");
                }
            }
            catch (Exception ex)
            {
                LogStartupError($"Error checking for updates", ex);
            }
        }

        private async Task ShowUpdateDialog(IVersionService versionService, VersionInfo latestVersion)
        {
            var currentVersion = versionService.GetCurrentVersion();

            Func<Task> downloadAndInstallAction = async () =>
            {
                await versionService.DownloadAndInstallUpdateAsync();
                System.Windows.Application.Current.Shutdown();
            };

            bool installNow = await UpdateDialog.ShowAsync(
                currentVersion,
                latestVersion,
                downloadAndInstallAction
            );

            LogStartupMessage(installNow
                ? "User chose to download and install the update"
                : "User chose to be reminded later");
        }

        #endregion

        #region Exception Handlers

        private void OnUnhandledException(object? sender, UnhandledExceptionEventArgs args)
        {
            var ex = args.ExceptionObject as Exception;
            LogStartupError($"Unhandled AppDomain exception: {ex?.Message}", ex);
            if (ex != null)
            {
                Report(ex, "background thread");
                if (args.IsTerminating)
                {
                    // The process ends now: keep a report for the next start to point to.
                    try
                    {
                        Winhance.Infrastructure.Features.Common.Services.ErrorReporter.Shared.SaveReport();
                    }
                    catch (Exception)
                    {
                        // nothing more can be done
                    }
                }
            }
        }

        private void OnDispatcherUnhandledException(object? sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs args)
        {
            LogStartupError($"Unhandled Dispatcher exception: {args.Exception.Message}", args.Exception);
            args.Handled = true; // Prevent the application from crashing
            Report(args.Exception, "window");
        }

        private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            LogStartupError($"Unobserved Task exception: {args.Exception.Message}", args.Exception);
            args.SetObserved(); // Prevent the application from crashing
            Report(args.Exception, "background task");
        }

        /// <summary>Records the error and shows the notice under the page (plan B11); never throws.</summary>
        private static void Report(Exception ex, string source)
        {
            try
            {
                Winhance.Infrastructure.Features.Common.Services.ErrorReporter.Shared.Report(ex, source);
            }
            catch (Exception)
            {
                // reporting must not cause another error
            }
        }

        /// <summary>
        /// UI tests only: WINHANCE_TEST_FAULT=1 makes one call into the search engine that cannot succeed (an entry
        /// point it does not have) a few seconds after the window shows, unhandled, to check the app survives it.
        /// </summary>
        private static void TestFaultIfAsked(Window window)
        {
            if (Environment.GetEnvironmentVariable("WINHANCE_TEST_FAULT") != "1")
            {
                return;
            }

            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                nexus_test_fault_entry_that_does_not_exist();
            };
            timer.Start();
        }

        [DllImport("nexus_core", CallingConvention = CallingConvention.Cdecl)]
        private static extern void nexus_test_fault_entry_that_does_not_exist();

        #endregion

        #region Logging Methods

        private static void LogStartupMessage(string message)
        {
            LogStartupError(message);
        }

        private static void LogStartupError(string message, Exception? ex = null)
        {
            string fullMessage = $"[{DateTime.Now}] {message}";
            if (ex != null)
            {
                fullMessage += $"\nException: {ex.Message}\nStack Trace: {ex.StackTrace}";
                if (ex.InnerException != null)
                {
                    fullMessage += $"\nInner Exception: {ex.InnerException.Message}";
                }
            }

            try
            {
                string logPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "Winhance",
                    "Logs",
                    "WinhanceStartupLog.txt"
                );

                var logDir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(logDir))
                {
                    Directory.CreateDirectory(logDir);
                    File.AppendAllText(logPath, $"{fullMessage}\n");
                }
            }
            catch (Exception logEx)
            {
                System.Diagnostics.Debug.WriteLine($"Startup logging failed: {logEx.Message}");
            }
        }

        private static void ShowStartupErrorMessage(Exception ex)
        {
            MessageBox.Show(
                $"Error during startup: {ex.Message}\n\nStack Trace:\n{ex.StackTrace}",
                "Startup Error",
                MessageBoxButton.OK,
                MessageBoxImage.Error
            );
        }

        #endregion
    }
}

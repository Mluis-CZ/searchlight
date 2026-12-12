using Searchlight.App.Services;
using Searchlight.Core.Services;
using Searchlight.Core.ViewModels;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;

namespace Searchlight.App;

public partial class App : Application
{
    private readonly ISingleInstanceService _singleInstanceService;
    private readonly IGlobalHotkeyService _globalHotkeyService;
    private readonly SystemTrayService _systemTrayService;
    private readonly WindowsStartupService _windowsStartupService;
    private readonly ISQLiteIndexRepository _indexRepository;
    private readonly ISearchRepository _searchRepository;
    private readonly ISearchRootService _rootService;
    private readonly ISearchService _searchService;
    private readonly IFileScanner _fileScanner;
    private readonly IIndexingCoordinator _indexingCoordinator;
    private readonly ContentIndexer _contentIndexer;
    private readonly IFileWatcherManager _fileWatcherManager;
    private readonly IExplorerService _explorerService;
    private readonly SearchViewModel _searchViewModel;
    private readonly RootManagementViewModel _rootManagementViewModel;
    private readonly IUserSettingsService _userSettingsService;
    private MainWindow? _mainWindow;
    private PreviewWindow? _previewWindow;

    // Must stay above Log: carries %LOCALAPPDATA%\BFISearch (the former name) over before anything opens files there
    private static readonly bool DataFolderMigrated = MigrateDataFolder();

    public static FileLog Log { get; } = new();

    private static bool MigrateDataFolder()
    {
        LegacyInstall.MigrateDataFolder();
        return true;
    }

    public App()
    {
        InitializeComponent();

        Log.AttachTraceListener();
        UnhandledException += (_, e) => Log.Write(LogLevel.Critical, "App", "Unhandled UI exception: " + e.Message, e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write(LogLevel.Critical, "App", "Unhandled exception", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log.Write(LogLevel.Error, "App", "Unobserved task exception", e.Exception);
            e.SetObserved();
        };
        Log.Write(LogLevel.Information, "App", $"Starting Searchlight {typeof(App).Assembly.GetName().Version} on {Environment.OSVersion}");

        var dbPath = LocalDatabaseConfig.GetDefaultDatabasePath();
        _userSettingsService = new UserSettingsService();
        _userSettingsService.Load();
        Searchlight.Core.Localization.Loc.SetLanguage(_userSettingsService.Current.Language);
        _singleInstanceService = AppPaths.IsDemo
            ? new SingleInstanceService(@"Local\Searchlight_Demo_Mutex", "Searchlight_Demo_Pipe")
            : new SingleInstanceService();
        _globalHotkeyService = new GlobalHotkeyService();
        _systemTrayService = new SystemTrayService();
        _windowsStartupService = new WindowsStartupService();
        _indexRepository = new SQLiteIndexRepository(dbPath, Log.CreateLogger<SQLiteIndexRepository>());
        _searchRepository = new SearchRepository(dbPath);
        _rootService = new SearchRootService(_indexRepository);
        _searchService = new SearchService(_searchRepository, _rootService);
        _fileScanner = new FileScanner(Log.CreateLogger<FileScanner>());
        _contentIndexer = new ContentIndexer(_indexRepository, Log.CreateLogger<ContentIndexer>());
        _indexingCoordinator = new IndexingCoordinator(_indexRepository, _rootService, _fileScanner,
            logger: Log.CreateLogger<IndexingCoordinator>(), contentIndexer: _contentIndexer);
        _fileWatcherManager = new FileWatcherManager(_rootService, _indexingCoordinator, Log.CreateLogger<FileWatcherManager>());
        _explorerService = new ExplorerService();
        var dispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        Action<Action>? uiDispatcher = dispatcherQueue is not null
            ? action =>
            {
                if (dispatcherQueue.HasThreadAccess)
                {
                    action();
                }
                else
                {
                    dispatcherQueue.TryEnqueue(() => action());
                }
            }
            : null;

        _searchViewModel = new SearchViewModel(_searchService, _rootService, _explorerService, uiDispatcher, _userSettingsService);
        _rootManagementViewModel = new RootManagementViewModel(_rootService, _indexingCoordinator, _windowsStartupService, uiDispatcher, _indexRepository);

        _searchViewModel.ItemNotFound += (_, result) => _ = Task.Run(async () =>
        {
            try
            {
                await _indexingCoordinator.ReconcileStaleItemAsync(result.RootId, result.FullPath);
            }
            catch (Exception ex)
            {
                Log.Write(LogLevel.Warning, "App", $"Stale-item repair failed for {result.FullPath}", ex);
            }
        });

        _rootService.RootsChanged += async (_, _) =>
        {
            try
            {
                await _fileWatcherManager.RefreshWatchersForEnabledRootsAsync();
            }
            catch
            {
            }
        };
    }

    /// <summary>
    /// Background-only: 2 min after start, then every 12 h. Touches the network share
    /// on its own schedule — never during launcher activation or search.
    /// </summary>
#if DEBUG
    /// <summary>
    /// Debug builds only: <c>--preview-smoke "file1|file2|..."</c> previews each file in turn (one every
    /// <c>SEARCHLIGHT_SMOKE_SECONDS</c>, default 12 s) so [PreviewPerf] timings can be measured in the real WebView2.
    /// </summary>
    private void StartPreviewSmokeRun(string[] cmdArgs)
    {
        var at = Array.FindIndex(cmdArgs, a => a == "--preview-smoke");
        Log.Write(LogLevel.Information, "Preview", $"[smoke] args: {string.Join(" ", cmdArgs.Skip(1))}");
        if (at < 0 || at + 1 >= cmdArgs.Length)
        {
            return;
        }
        var files = cmdArgs[at + 1].Split('|', StringSplitOptions.RemoveEmptyEntries);
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("SEARCHLIGHT_SMOKE_SECONDS"), out var s) ? s : 12;
        var activate = Environment.GetEnvironmentVariable("SEARCHLIGHT_SMOKE_ACTIVATE") != "0"; // 0 = like arrowing in the launcher
        var exitAfter = Environment.GetEnvironmentVariable("SEARCHLIGHT_SMOKE_EXIT") == "1";
        var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _ = Task.Run(async () =>
        {
            await Task.Delay(2000);
            foreach (var file in files)
            {
                var info = new FileInfo(file);
                var result = new Searchlight.Core.Models.SearchResult
                {
                    Name = info.Name, FullPath = info.FullName, ParentPath = info.DirectoryName ?? string.Empty,
                    Extension = info.Extension, Size = info.Exists ? info.Length : null,
                    ModifiedUtc = info.Exists ? info.LastWriteTimeUtc : null, RootName = "Smoke",
                };
                Log.Write(LogLevel.Information, "Preview", $"[smoke] {info.Name} exists={info.Exists}");
                queue.TryEnqueue(() =>
                {
                    Log.Write(LogLevel.Information, "Preview", $"[smoke] foreground before: {ForegroundTitle()}");
                    var preview = _mainWindow!.PreviewWindowFactory!();
                    preview.ShowFor(result, activate);
                    if (Environment.GetEnvironmentVariable("SEARCHLIGHT_SMOKE_CONFIRM") == "1")
                    {
                        preview.SmokeLoadAnyway(); // large files: as if "Load anyway" was clicked
                    }
                });
                await Task.Delay(TimeSpan.FromSeconds(seconds));
                queue.TryEnqueue(() => Log.Write(LogLevel.Information, "Preview", $"[smoke] foreground: {ForegroundTitle()}"));
            }
            if (exitAfter)
            {
                queue.TryEnqueue(() => _mainWindow!.ExitApplication());
            }
        });
    }

    /// <summary>
    /// Debug builds only: <c>--autocomplete-smoke "ep|bat|ext:d|in:b"</c> shows the launcher and types each
    /// phrase one character at a time (150 ms apart) against the real local index, so the view model logs
    /// <c>[AutocompletePerf]</c> per keystroke; logs the ghost text shown after each phrase.
    /// </summary>
    private void StartAutocompleteSmokeRun(string[] cmdArgs)
    {
        var at = Array.FindIndex(cmdArgs, a => a == "--autocomplete-smoke");
        if (at < 0 || at + 1 >= cmdArgs.Length)
        {
            return;
        }
        var phrases = cmdArgs[at + 1].Split('|', StringSplitOptions.RemoveEmptyEntries);
        var exitAfter = Environment.GetEnvironmentVariable("SEARCHLIGHT_SMOKE_EXIT") == "1";
        var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _ = Task.Run(async () =>
        {
            await Task.Delay(3000);
            queue.TryEnqueue(() => _mainWindow!.ActivateLauncherImmediate());
            await Task.Delay(1000);
            foreach (var phrase in phrases)
            {
                for (var i = 1; i <= phrase.Length; i++)
                {
                    var typed = phrase[..i];
                    queue.TryEnqueue(() => _mainWindow!.SmokeType(typed));
                    await Task.Delay(150);
                }
                await Task.Delay(1200);
                queue.TryEnqueue(() => Log.Write(LogLevel.Information, "Search", $"[smoke] autocomplete {_mainWindow!.SmokeGhostState()}"));
                await Task.Delay(300);
            }
            if (Environment.GetEnvironmentVariable("SEARCHLIGHT_SMOKE_SHORTCUTS") == "1")
            {
                queue.TryEnqueue(() => _mainWindow!.SmokeOpenShortcuts());
            }
            // SEARCHLIGHT_SMOKE_WATCH=n: log the ghost state every second for n s (for real key presses).
            var watch = int.TryParse(Environment.GetEnvironmentVariable("SEARCHLIGHT_SMOKE_WATCH"), out var w) ? w : 0;
            for (var i = 0; i < watch; i++)
            {
                await Task.Delay(1000);
                queue.TryEnqueue(() => Log.Write(LogLevel.Information, "Search", $"[smoke] watch {_mainWindow!.SmokeGhostState()}"));
            }
            if (exitAfter)
            {
                queue.TryEnqueue(() => _mainWindow!.ExitApplication());
            }
        });
    }

    private static string ForegroundTitle()
    {
        var text = new System.Text.StringBuilder(256);
        _ = GetWindowText(GetForegroundWindow(), text, text.Capacity);
        return text.ToString();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowText(nint hwnd, System.Text.StringBuilder text, int max);
#endif

    private void StartUpdateChecks(Microsoft.UI.Dispatching.DispatcherQueue dispatcherQueue)
    {
        var current = typeof(App).Assembly.GetName().Version ?? new Version(0, 0);
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMinutes(2));
            while (true)
            {
                var settings = _userSettingsService.Current;
                var update = UpdateChecker.FindNewer(settings.UpdateFolder, current);
                if (update is not null && update.Version.ToString() != settings.SkippedUpdateVersion)
                {
                    Log.Write(LogLevel.Information, "Update", $"Update {update.Version} available at {update.InstallerPath}");
                    dispatcherQueue.TryEnqueue(() => _mainWindow?.ShowUpdateAvailable(update, fromBackgroundCheck: true));
                }
                await Task.Delay(TimeSpan.FromHours(12));
            }
        });
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Rule 27 & 36.30: Single-instance behavior; second launch activates existing process
        if (!_singleInstanceService.TryAcquirePrimaryInstance())
        {
            await _singleInstanceService.NotifyPrimaryInstanceAsync();
            Exit();
            return;
        }

        if (!AppPaths.IsDemo)
        {
            ToastNotifier.Register(); // primary instance only; before any window/notification
        }

        // Spec Section 27 Startup Lifecycle:
        // start -> initialize SQLite -> initialize services -> start watchers -> schedule periodic sync -> remain in background
        await _indexRepository.InitializeAsync();
        try
        {
            if (!AppPaths.IsDemo && CompanyConfig.TryLoad() is { } company &&
                await company.ApplyAsync(_rootService, _userSettingsService))
            {
                Log.Write(LogLevel.Information, "App", $"Applied company.json version {company.Version}");
            }
        }
        catch (Exception ex)
        {
            Log.Write(LogLevel.Warning, "App", "company.json could not be applied", ex);
        }
        await _searchViewModel.InitializeAsync();
        await _rootManagementViewModel.LoadRootsAsync();

        _ = _fileWatcherManager.RefreshWatchersForEnabledRootsAsync();
        if (_userSettingsService.Current.PeriodicSyncMinutes > 0)
        {
            _indexingCoordinator.StartPeriodicSync(TimeSpan.FromMinutes(_userSettingsService.Current.PeriodicSyncMinutes));
        }

        // Automatically scan unindexed roots and synchronize existing enabled roots in the background
        // (running each root concurrently so smaller shares finish immediately without waiting behind huge shares).
        var cmdArgs = Environment.GetCommandLineArgs();
        bool startInBackground = cmdArgs.Any(a => string.Equals(a, WindowsStartupService.BackgroundStartupArg, StringComparison.OrdinalIgnoreCase));

        _ = Task.Run(async () =>
        {
            if (startInBackground)
            {
                // Windows-startup launch: everyone signs in around 8:00 — spread the first
                // file-server scan over a few minutes instead of all PCs hitting it at once.
                await Task.Delay(TimeSpan.FromSeconds(Random.Shared.Next(30, 300)));
            }
            var roots = await _rootService.GetEnabledRootsAsync();
            var tasks = roots.Select(r =>
                r.IndexedItemCount == 0 || r.Status == Searchlight.Core.Models.SearchRootStatus.Error
                    ? _indexingCoordinator.StartInitialScanAsync(r.Id)
                    : _indexingCoordinator.SynchronizeRootAsync(r.Id));
            await Task.WhenAll(tasks);
        });

        _mainWindow = new MainWindow(
            _searchViewModel,
            _rootManagementViewModel,
            _globalHotkeyService,
            _singleInstanceService,
            _systemTrayService,
            _userSettingsService);

        // One preview window for the app's lifetime, created on first use (WebView2 starts then)
        _mainWindow.PreviewWindowFactory = () => _previewWindow ??= new PreviewWindow(_searchViewModel, _userSettingsService);

        if (!AppPaths.IsDemo)
        {
            StartUpdateChecks(dispatcherQueue: Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
        }
#if DEBUG
        StartPreviewSmokeRun(cmdArgs);
        StartAutocompleteSmokeRun(cmdArgs);
#endif

        _mainWindow.Closed += (_, _) =>
        {
            _previewWindow?.Shutdown();
            _fileWatcherManager.Dispose();
            _indexingCoordinator.Dispose();
            _contentIndexer.Dispose();
        };

        // Spec Section 27 & Rules Section 25: When started with --background (Windows startup),
        // remain in background; when launched interactively by the user, show the launcher immediately.
        if (startInBackground)
        {
            _mainWindow.HideLauncher();
        }
        else
        {
            _mainWindow.ActivateLauncherImmediate();
        }
    }
}

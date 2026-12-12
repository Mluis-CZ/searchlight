using System.Diagnostics;
using System.Runtime.InteropServices;
using Searchlight.App.Services;
using Searchlight.Core.Localization;
using Searchlight.Core.Models;
using Searchlight.Core.Services;
using Searchlight.Core.ViewModels;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace Searchlight.App;

public sealed partial class MainWindow : Window
{
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWCP_DEFAULT = 0;
    private const int DWMWCP_ROUND = 2;
    private const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);
    private const int DWMWA_COLOR_DEFAULT = unchecked((int)0xFFFFFFFF);

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_LAYERED = 0x00080000L;
    private const uint LWA_ALPHA = 0x2;
    private const int GCLP_HBRBACKGROUND = -10;
    private const long WS_BORDER = 0x00800000L;
    private const long WS_DLGFRAME = 0x00400000L;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    private readonly IGlobalHotkeyService _hotkeyService;
    private readonly ISingleInstanceService _singleInstanceService;
    private readonly SystemTrayService _systemTrayService;
    private readonly IUserSettingsService _settingsService;
    private readonly nint _hwnd;
    private readonly AppWindow _appWindow;
    private bool _allowProcessExit;
    private bool _isLauncherVisible;
    private bool _isApplyingSettings;

    public SearchViewModel ViewModel { get; }
    public RootManagementViewModel RootManagement { get; }

    public MainWindow(
        SearchViewModel viewModel,
        RootManagementViewModel rootManagement,
        IGlobalHotkeyService hotkeyService,
        ISingleInstanceService singleInstanceService,
        SystemTrayService systemTrayService,
        IUserSettingsService settingsService)
    {
        ViewModel = viewModel;
        ViewModel.ItemNotFound += async (_, result) => await ShowItemNotFoundDialogAsync(result);

        // Phase 1 warm-up: fill OS/SQLite page caches in the background so the
        // first Ctrl+Space query doesn't pay the ~16s cold-disk penalty.
        _ = Task.Run(() => SearchRepository.WarmUpIndexAsync());
        RootManagement = rootManagement;
        _hotkeyService = hotkeyService;
        _singleInstanceService = singleInstanceService;
        _systemTrayService = systemTrayService;
        _settingsService = settingsService;

        InitializeComponent();
        UiTranslator.Translate(RootGrid); // static XAML text → Czech when selected (no-op in English)

        TrySetSystemBackdrop();

        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Microsoft.UI.Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);

        ApplyUserSettings();

        ConfigureWindowChrome();
        ApplyPresentationLayout(ViewModel.CurrentPresentationMode);
        UpdateEmptyStateVisibility();

        // Register single global hotkey and single tray icon
        if (!AppPaths.IsDemo) // the installed copy owns the hotkey
        {
            _hotkeyService.Register(_hwnd);
        }
        ApplySavedHotkey();
        _hotkeyService.HotkeyPressed += OnGlobalHotkeyPressed;

        _systemTrayService.Initialize(_hwnd);
        _systemTrayService.OpenLauncherRequested += (_, _) => DispatcherQueue.TryEnqueue(ActivateLauncherImmediate);
        _systemTrayService.OpenLocationsRequested += (_, _) => DispatcherQueue.TryEnqueue(OpenLocationsSettingsImmediate);
        _systemTrayService.ExitRequested += (_, _) => DispatcherQueue.TryEnqueue(ExitApplication);
        // Notification / tray "Install update": open the launcher where the Install banner is
        void OpenUpdateBanner() => DispatcherQueue.TryEnqueue(() =>
        {
            ActivateLauncherImmediate();
            UpdateInfoBar.IsOpen = _availableUpdate is not null;
        });
        _systemTrayService.UpdateRequested += (_, _) => OpenUpdateBanner();
        ToastNotifier.Activated += (_, _) => OpenUpdateBanner(); // fires on a toast thread

        _singleInstanceService.SecondInstanceActivated += OnSecondInstanceActivated;

        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(SearchViewModel.HasNoResults) or nameof(SearchViewModel.IsSearching) or nameof(SearchViewModel.StatusText) or nameof(SearchViewModel.Query) or nameof(SearchViewModel.HasRecentSearches) or nameof(SearchViewModel.HasRecentFiles) or nameof(SearchViewModel.HasFavorites))
            {
                DispatcherQueue.TryEnqueue(UpdateEmptyStateVisibility);
            }

            if (args.PropertyName == nameof(SearchViewModel.Query) && ViewModel.IsSettingsOpen && !string.IsNullOrEmpty(ViewModel.Query))
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    ViewModel.IsSettingsOpen = false;
                    RootSettingsPanel.Visibility = Visibility.Collapsed;
                    SearchResultsPanel.Visibility = Visibility.Visible;
                    SyncViewSelector();
                });
            }
        };

        // Quick start chips track the scope / file-type state from any UI that changes it
        ViewModel.ScopeOptions.CollectionChanged += (_, _) => DispatcherQueue.TryEnqueue(BuildQuickLocationChips);
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(SearchViewModel.SelectedScope) or nameof(SearchViewModel.SelectedFileTypeFilter))
            {
                DispatcherQueue.TryEnqueue(SyncQuickStartChips);
            }
        };
        QuickStartPanel.ActualThemeChanged += (_, _) => SyncQuickStartChips();
        BuildQuickLocationChips();

        // Result list replaced → drop every queued icon job so stale rows don't
        // keep the thumbnail workers busy on rows the user will never see.
        ViewModel.Results.CollectionChanged += (_, args) =>
        {
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
            {
                Services.ShellThumbnailService.CancelPendingThumbnails();
            }
        };

        RootManagement.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(RootManagementViewModel.IsBusyIndexing))
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    IndexingProgressBar.Visibility = RootManagement.IsBusyIndexing
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                });
            }
        };

        ViewModel.RequestCloseLauncher += (_, _) => HideLauncher();
        ViewModel.PresentationModeChanged += (_, mode) =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_isApplyingSettings)
                {
                    ApplyPresentationLayout(mode);
                    return;
                }
                _settingsService.Current.PresentationMode = mode;
                _settingsService.Save();

                // Animated switch: the old layout leaves the way it normally closes, the window moves
                // while invisible, then the new layout comes in from its own edge.
                if (_isLauncherVisible && Motion.Enabled && !_settingsService.Current.UseNativeWindowChrome)
                {
                    BeginLayoutTransition(mode);
                    return;
                }
                ApplyPresentationLayout(mode);
                PlayPresentationEntranceStoryboard(mode);
            });
        };

        _appWindow.Closing += OnAppWindowClosing;
        Closed += OnWindowClosed;

        // Hide automatically when focus leaves the window (native panel behavior)
        Activated += OnWindowActivated;

        // Global launcher shortcuts: handledEventsToo catches keys consumed internally
        // by focused controls (e.g. Enter/arrows inside the results ListView)
        RootGrid.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(RootGrid_KeyDownCore), handledEventsToo: true);
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(SearchViewModel.AutocompleteSuffix) or nameof(SearchViewModel.Query))
            {
                QueueAutocompleteGhostUpdate();
            }
        };
        SearchInputBox.SelectionChanged += (_, _) => QueueAutocompleteGhostUpdate();
        SearchInputBox.SizeChanged += (_, _) => QueueAutocompleteGhostUpdate();

        // Free-move: any non-interactive area (top band, footer, margins, empty space)
        // starts a pointer-capture window drag when "Movable panel" is enabled
        RootGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(RootGrid_DragPointerPressed), handledEventsToo: false);
        RootGrid.PointerMoved += RootGrid_DragPointerMoved;
        RootGrid.PointerReleased += RootGrid_DragPointerReleased;
        RootGrid.PointerCaptureLost += RootGrid_DragPointerCaptureLost;
        _appWindow.Changed += OnAppWindowChanged;
    }

    /// <summary>
    /// Applies persisted user preferences (theme, presentation mode, options bar state, hotkey selection).
    /// </summary>
    private void ApplyUserSettings()
    {
        _isApplyingSettings = true;
        try
        {
            var settings = _settingsService.Current;

            ApplyAppTheme(settings.Theme);

            ViewModel.SetPresentationMode(settings.PresentationMode);

            HotkeyComboBox.ItemsSource = HotkeyPresets.All;
            HotkeyComboBox.DisplayMemberPath = nameof(HotkeyPreset.DisplayName);
            HotkeyComboBox.SelectedItem = HotkeyPresets.FromDisplayName(settings.Hotkey);

            GlobalExcludedExtensionsBox.Text = settings.GlobalExcludedExtensions ?? string.Empty;
            GlobalExcludedPrefixesBox.Text = settings.GlobalExcludedPrefixes ?? string.Empty;
            ViewModel.SetGlobalExclusions(GlobalExcludedExtensionsBox.Text, GlobalExcludedPrefixesBox.Text);

            var maxLimit = settings.MaxResultsLimit is 100 or 250 ? settings.MaxResultsLimit : 50;
            ViewModel.SetResultLimit(maxLimit);
            SelectComboBoxItemByTag(MaxResultsComboBox, maxLimit.ToString());

            var thumbMode = string.IsNullOrWhiteSpace(settings.ThumbnailMode) ? "CacheOnlyUnc" : settings.ThumbnailMode;
            ShellThumbnailService.ThumbnailMode = thumbMode;
            SelectComboBoxItemByTag(ThumbnailModeComboBox, thumbMode);

            var syncMin = settings.PeriodicSyncMinutes is 0 or 15 or 30 or 60 ? settings.PeriodicSyncMinutes : 30;
            SelectComboBoxItemByTag(SyncIntervalComboBox, syncMin.ToString());

            FreeMoveToggleSwitch.IsOn = settings.AllowWindowFreeMove;
            NativeChromeToggleSwitch.IsOn = settings.UseNativeWindowChrome;
            SelectComboBoxItemByTag(HistoryModeComboBox, ViewModel.HistoryMode switch
            {
                RecentHistoryMode.Files => "Files",
                RecentHistoryMode.Off => "Off",
                _ => "Searches"
            });
            ApplyPinState(settings.KeepPanelOpen);
            ResultsViewItem.Text = Loc.T("Results");
            LocationsViewItem.Text = Loc.T("Locations");
            QuickStartToggleSwitch.IsOn = settings.ShowQuickStart;
            AutocompleteToggleSwitch.IsOn = ViewModel.AutocompleteEnabled;
            SearchContentsToggleSwitch.IsOn = ViewModel.SearchFileContents;
            foreach (var section in SidePanelSections())
            {
                section.IsExpanded = settings.SidePanelOpenSections.Contains((string)section.Tag, StringComparer.OrdinalIgnoreCase);
            }
            UpdateFolderBox.Text = settings.UpdateFolder ?? string.Empty;
            SelectComboBoxItemByTag(LanguageComboBox, settings.Language is "en" or "cs" ? settings.Language : "System");
            AppVersionText.Text = $"Searchlight {typeof(App).Assembly.GetName().Version?.ToString(3)}";
            UpdateFreeMoveUi();

            SetCompanionPanelVisible(settings.CompanionPanelOpen, updateWindowBounds: false);
            if (!settings.CompanionPanelOpen)
            {
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, PrerealizeCompanionPanel);
            }
        }
        finally
        {
            _isApplyingSettings = false;
        }
    }

    private static void SelectComboBoxItemByTag(ComboBox comboBox, string tagValue)
    {
        foreach (var item in comboBox.Items)
        {
            if (item is ComboBoxItem cbi &&
                string.Equals(cbi.Tag?.ToString(), tagValue, StringComparison.OrdinalIgnoreCase))
            {
                comboBox.SelectedItem = cbi;
                return;
            }
        }

        if (comboBox.Items.Count > 0)
        {
            comboBox.SelectedIndex = 0;
        }
    }

    private EventHandler<object>? _windowBoundsAnimationHandler;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _positionSaveTimer;
    private bool _isCompanionOpen;

    private void StopWindowBoundsAnimation()
    {
        if (_windowBoundsAnimationHandler is not null)
        {
            CompositionTarget.Rendering -= _windowBoundsAnimationHandler;
            _windowBoundsAnimationHandler = null;
            SetWindowRgn(_hwnd, nint.Zero, true); // an interrupted reveal must not leave a clip behind
            MainColumn.Width = new GridLength(1, GridUnitType.Star); // nor a frozen column
            RootGridTranslateTransform.X = 0; // nor a page pushed aside by the preview panel reveal
            RootGrid.Width = double.NaN;
            RootGrid.HorizontalAlignment = HorizontalAlignment.Stretch;
            if (!_isPeekPinned && PeekPanelColumn.Width.Value > 0)
            {
                PeekSidePanel.Visibility = Visibility.Collapsed;
                PeekPanelColumn.Width = new GridLength(0);
            }
        }
    }

    private void SetCompanionPanelVisible(bool isOpen, bool updateWindowBounds)
    {
        StopWindowBoundsAnimation();
        ClosePeekFlyout();
        _isCompanionOpen = isOpen;

        // The header/footer bands only cover the main column: corners at a panel seam are squared off
        UpdateBandCorners();

        if (isOpen)
        {
            CompanionPanelColumn.Width = new GridLength(330);
            CompanionSidePanel.Visibility = Visibility.Visible;
            SetToggleLook(ToggleCompanionPanelButton, true);
            ToolTipService.SetToolTip(ToggleCompanionPanelButton, Loc.T("Hide Settings & Filters side panel (Ctrl + B)"));

            if (!updateWindowBounds)
            {
                CompanionSidePanel.Opacity = 1;
                CompanionPanelTranslateTransform.X = 0;
                return;
            }

            AnimateCompanionWindowTransition(opening: true);
        }
        else
        {
            SetToggleLook(ToggleCompanionPanelButton, false);
            ToolTipService.SetToolTip(ToggleCompanionPanelButton, Loc.T("Open Settings & Filters side panel (Ctrl + B)"));

            if (!updateWindowBounds || CompanionSidePanel.Visibility != Visibility.Visible)
            {
                CompanionPanelColumn.Width = new GridLength(0);
                CompanionSidePanel.Visibility = Visibility.Collapsed;
                CompanionSidePanel.Opacity = 1;
                CompanionPanelTranslateTransform.X = 0;
                if (updateWindowBounds)
                {
                    ApplyPresentationLayout(ViewModel.CurrentPresentationMode);
                }
                return;
            }

            AnimateCompanionWindowTransition(opening: false);
        }
    }

    /// <summary>
    /// Applies the side panel's control templates once while it is closed, so the first
    /// Ctrl+B does not build seven Expanders, ComboBoxes and toggles mid-animation (that
    /// showed as an empty panel that "got populated" while it slid in). Measuring a
    /// briefly visible element is enough; Collapsed keeps the realized templates.
    /// </summary>
    private void PrerealizeCompanionPanel()
    {
        if (_isCompanionOpen || CompanionSidePanel.Visibility == Visibility.Visible)
        {
            return;
        }
        CompanionSidePanel.Visibility = Visibility.Visible;
        CompanionSidePanel.Measure(new Windows.Foundation.Size(330, Math.Max(400, RootGrid.ActualHeight)));
        CompanionSidePanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Opens/closes the side panel without ever showing window area XAML has not drawn.
    /// WinUI 3 composition lags an HWND resize by a frame or more, so growing the window
    /// per frame left a black strip at the growing edge. Instead the window is resized
    /// ONCE while a window region keeps it visually at its old size; after XAML has
    /// rendered the new layout, only the region (a clip) and the window position animate,
    /// which reveals already-drawn pixels. The region is removed at the end so DWM's
    /// rounded corners return. Closing runs the same steps backwards (shrink last).
    /// </summary>
    private void AnimateCompanionWindowTransition(bool opening)
    {
        var mode = ViewModel.CurrentPresentationMode;
        var start = new RectInt32(_appWindow.Position.X, _appWindow.Position.Y, _appWindow.Size.Width, _appWindow.Size.Height);
        var end = ComputeTargetWindowRect(mode, opening ? 330.0 : 0.0);
        double durationMs = !Motion.Enabled ? 0.001 : opening ? 220.0 : 170.0;

        // The panel stays fully drawn the whole time: the moving window region IS the animation.
        // Fading or sliding the content inside the revealed area showed the bare (translucent)
        // window backdrop before the content, which read as an empty panel on bright wallpapers.
        CompanionSidePanel.Visibility = Visibility.Visible;
        CompanionPanelColumn.Width = new GridLength(330);
        CompanionPanelTranslateTransform.X = 0.0;

        // Native-chrome windows keep their size: the panel grows inside the window.
        bool resizes = end.Width != start.Width || end.Height != start.Height;
        CompanionSidePanel.Opacity = resizes || !opening ? 1.0 : 0.0;
        // The wide (panel-open) size; the window keeps it for the whole animation.
        var wide = opening ? end : start;
        var narrowWidth = opening ? start.Width : end.Width;
        int cornerDiameter = (int)Math.Round(16 * (GetDpiForWindow(_hwnd) / 96.0));

        if (resizes && opening)
        {
            // Clip to the current size first, then grow — the new area stays hidden.
            SetWindowRgn(_hwnd, CreateRoundRectRgn(0, 0, start.Width + 1, start.Height + 1, cornerDiameter, cornerDiameter), true);
            SetWindowPos(_hwnd, 0, start.X, start.Y, wide.Width, wide.Height, SWP_NOZORDER | SWP_NOACTIVATE);
        }

        int warmupFrames = resizes && opening ? 3 : 0; // let XAML lay out and present the wide layout
        Stopwatch? sw = null;
        // Closing, after the reveal: frames to wait so XAML presents the panel-less layout before the
        // window shrinks, then so it presents at the new size before the clip goes (see below)
        int settleFrames = -1;

        _windowBoundsAnimationHandler = (_, _) =>
        {
            if (warmupFrames-- > 0)
            {
                return;
            }
            if (settleFrames >= 0)
            {
                if (settleFrames-- > 0)
                {
                    if (settleFrames == 1)
                    {
                        // Panel-less layout is on screen (main column frozen at the narrow width): shrink.
                        // The visible pixels already match the narrow window, so nothing moves.
                        _appWindow.MoveAndResize(end);
                    }
                    return;
                }
                StopWindowBoundsAnimation(); // drops the clip and unfreezes the main column (same width now)
                return;
            }
            sw ??= Stopwatch.StartNew();
            double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / durationMs, 0.0, 1.0);
            double eased = 1.0 - Math.Pow(1.0 - t, 3.0); // cubic ease-out
            double openFactor = opening ? eased : 1.0 - eased;

            if (resizes)
            {
                int x = (int)Math.Round(Lerp(start.X, end.X, eased));
                int y = (int)Math.Round(Lerp(start.Y, end.Y, eased));
                int visibleWidth = (int)Math.Round(Lerp(narrowWidth, wide.Width, openFactor));
                SetWindowRgn(_hwnd, CreateRoundRectRgn(0, 0, visibleWidth + 1, wide.Height + 1, cornerDiameter, cornerDiameter), true);
                SetWindowPos(_hwnd, 0, x, y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
            else
            {
                // Standard frame: the window keeps its size, so the panel fades over the results instead
                CompanionSidePanel.Opacity = openFactor;
            }


            if (t < 1.0)
            {
                return;
            }

            if (!opening && resizes)
            {
                // The old ending dropped the clip first (StopWindowBoundsAnimation) while the window
                // was still wide, so the whole panel flashed back for a frame before the shrink.
                // Keep the clip; freeze the main column at its current width so collapsing the
                // panel and shrinking the window change nothing visible; let XAML present each step.
                MainColumn.Width = new GridLength(Math.Max(1.0, MainColumn.ActualWidth));
                CompanionPanelColumn.Width = new GridLength(0);
                CompanionSidePanel.Visibility = Visibility.Collapsed;
                settleFrames = 4; // 2 frames to present, shrink, 2 frames at the new size, then unclip
                return;
            }

            StopWindowBoundsAnimation();
            CompanionSidePanel.Opacity = 1.0;
            CompanionPanelTranslateTransform.X = 0;
            if (!opening)
            {
                // Standard frame: the window keeps its size, the faded-out panel just goes
                CompanionPanelColumn.Width = new GridLength(0);
                CompanionSidePanel.Visibility = Visibility.Collapsed;
            }
            _appWindow.MoveAndResize(end);
            SetWindowRgn(_hwnd, nint.Zero, true);
        };

        CompositionTarget.Rendering += _windowBoundsAnimationHandler;
    }

    private static double Lerp(double a, double b, double t) => a + ((b - a) * t);

    private void ApplySavedHotkey()
    {
        var preset = HotkeyPresets.FromDisplayName(_settingsService.Current.Hotkey);
        if (!string.Equals(preset.DisplayName, HotkeyPresets.DefaultDisplayName, StringComparison.Ordinal))
        {
            // Default Ctrl + Space was already registered by _hotkeyService.Register; re-register only when different
            _hotkeyService.UpdateHotkey(preset.Modifiers, preset.VirtualKey);
        }
    }

    private void TrySetSystemBackdrop()
    {
        try
        {
            SystemBackdrop = new DesktopAcrylicBackdrop();
        }
        catch
        {
            // Fallback to theme surface if Acrylic is unsupported
        }
    }

    private void ConfigureWindowChrome()
    {
        var useNativeChrome = _settingsService.Current.UseNativeWindowChrome;

        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsMaximizable = useNativeChrome;
            presenter.IsMinimizable = useNativeChrome;
            presenter.IsResizable = useNativeChrome;
            presenter.SetBorderAndTitleBar(hasBorder: useNativeChrome, hasTitleBar: useNativeChrome);
            // Not topmost while the preview window is open: a topmost launcher would cover a maximized preview
            presenter.IsAlwaysOnTop = !useNativeChrome && !_settingsService.Current.KeepPanelOpen && _preview is not { IsShown: true };
        }

        try
        {
            ExtendsContentIntoTitleBar = !useNativeChrome;

            long style = GetWindowLongPtr(_hwnd, GWL_STYLE);
            if (useNativeChrome)
            {
                style |= WS_BORDER | WS_DLGFRAME;
            }
            else
            {
                // Fully borderless panel like native Windows 11 flyouts
                style &= ~WS_BORDER;
                style &= ~WS_DLGFRAME;
            }
            SetWindowLongPtr(_hwnd, GWL_STYLE, style);
            SetWindowPos(_hwnd, 0, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED);
        }
        catch
        {
        }

        // Apply custom Searchlight window & taskbar icon
        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Searchlight.ico");
            if (File.Exists(iconPath))
            {
                _appWindow.SetIcon(iconPath);
            }
        }
        catch
        {
        }

        try
        {
            // Paint any not-yet-composed client area (a strip exposed while the window grows
            // for the side panel, the first frame after show) in the panel's own tone instead
            // of white (class default) or black (no brush).
            ApplyWindowBackgroundBrush();

            // Clear the layered-alpha style used for the flash-free native show when
            // switching back to the borderless flyout (it can interfere with acrylic)
            if (!useNativeChrome)
            {
                long exStyle = GetWindowLongPtr(_hwnd, GWL_EXSTYLE);
                if ((exStyle & WS_EX_LAYERED) != 0)
                {
                    SetWindowLongPtr(_hwnd, GWL_EXSTYLE, exStyle & ~WS_EX_LAYERED);
                }
            }
        }
        catch
        {
        }

        try
        {
            // Rounded corners only for the borderless flyout look; system default in native mode
            int preference = useNativeChrome ? DWMWCP_DEFAULT : DWMWCP_ROUND;
            DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));

            int borderColor = useNativeChrome ? DWMWA_COLOR_DEFAULT : DWMWA_COLOR_NONE;
            DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
        }
        catch
        {
        }

        ApplyTitlebarTheme();
        ApplyTitlebarThemeDeferred();
    }

    /// <summary>
    /// Re-applies the caption colors shortly after a frame change. When the title bar
    /// is toggled at runtime, DWM rebuilds the frame asynchronously and re-applies the
    /// system accent color, overwriting our caption color — re-applying once it has
    /// settled keeps the caption matching the app theme.
    /// </summary>
    private void ApplyTitlebarThemeDeferred()
    {
        foreach (var delayMs in new[] { 150, 600, 1500 })
        {
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(delayMs);
            timer.IsRepeating = false;
            timer.Tick += (t, _) =>
            {
                t.Stop();
                ApplyTitlebarTheme();
            };
            timer.Start();
        }
    }

    /// <summary>
    /// Forces the native title bar to match the app theme (dark/light). Without this,
    /// Windows colors the caption with the user's accent color (e.g. red) whenever
    /// "Show accent color on title bars" is enabled in Personalization settings.
    /// </summary>
    private void ApplyTitlebarTheme()
    {
        if (!_settingsService.Current.UseNativeWindowChrome || _appWindow is null)
        {
            return;
        }

        try
        {
            // ActualTheme resolves ElementTheme.Default to what Windows is actually using
            bool dark = RootGrid.ActualTheme != ElementTheme.Light;

            var caption = dark
                ? Windows.UI.Color.FromArgb(255, 0x20, 0x20, 0x20)
                : Windows.UI.Color.FromArgb(255, 0xF3, 0xF3, 0xF3);
            var text = dark
                ? Windows.UI.Color.FromArgb(255, 0xFF, 0xFF, 0xFF)
                : Windows.UI.Color.FromArgb(255, 0x1B, 0x1B, 0x1B);
            var inactiveText = dark
                ? Windows.UI.Color.FromArgb(255, 0x9A, 0x9A, 0x9A)
                : Windows.UI.Color.FromArgb(255, 0x6B, 0x6B, 0x6B);

            // Go through the AppWindow.TitleBar API (not raw DWMWA_CAPTION_COLOR) so the
            // WinUI presenter re-applies OUR colors itself every time it rebuilds the
            // non-client frame — otherwise it resets the caption to the system accent.
            var titleBar = _appWindow.TitleBar;
            titleBar.BackgroundColor = caption;
            titleBar.InactiveBackgroundColor = caption;
            titleBar.ForegroundColor = text;
            titleBar.InactiveForegroundColor = inactiveText;
            titleBar.ButtonBackgroundColor = caption;
            titleBar.ButtonInactiveBackgroundColor = caption;
            titleBar.ButtonForegroundColor = text;
            titleBar.ButtonInactiveForegroundColor = inactiveText;
            // Leave ButtonHover*/ButtonPressed* unset: Windows keeps the native grey hover
            // on minimize/maximize and the red hover on close.

            int immersiveDark = dark ? 1 : 0;
            DwmSetWindowAttribute(_hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref immersiveDark, sizeof(int));
        }
        catch
        {
        }
    }

    private void UpdateEmptyStateVisibility()
    {
        UpdateFavoritesPanel();
        // Refine bar stays visible on "no results" so a too-narrow date filter can be undone
        RefineBar.Visibility = string.IsNullOrWhiteSpace(ViewModel.Query) ? Visibility.Collapsed : Visibility.Visible;

        // Quick start chips only while the box is empty (results get the full height)
        QuickStartPanel.Visibility = _settingsService.Current.ShowQuickStart &&
            !ViewModel.IsSearching && string.IsNullOrWhiteSpace(ViewModel.Query)
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (ViewModel.IsSearching)
        {
            HideRecents();
            SearchingStateText.Text = Loc.F("Searching for \"{0}\"…", ViewModel.Query.Trim());
            SearchingStatePanel.Visibility = Visibility.Visible;
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            return;
        }

        SearchingStatePanel.Visibility = Visibility.Collapsed;

        if (!ViewModel.HasNoResults)
        {
            // Fade the list only when it replaces another state (empty, recents,
            // no-results); results updating while typing stay instant.
            bool fromOtherState = !_resultsStateShown;
            _resultsStateShown = true;
            HideRecents();
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            if (fromOtherState)
            {
                FadeIn(ActiveResultsView);
            }
            return;
        }
        _resultsStateShown = false;

        var hasQuery = !string.IsNullOrWhiteSpace(ViewModel.Query);

        // Empty box + history → the active history list (searches OR files) takes the
        // empty state; HistoryMode guarantees at most one of them qualifies.
        UIElement? historyPanel = hasQuery ? null
            : ViewModel.HasRecentSearches ? RecentSearchesPanel
            : ViewModel.HasRecentFiles ? RecentFilesPanel
            : null;
        if (historyPanel is not null)
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            HideRecents(except: historyPanel);
            if (historyPanel.Visibility != Visibility.Visible)
            {
                ViewModel.RefreshRecentTimes(); // "5 min ago" stays accurate each time it opens
                historyPanel.Visibility = Visibility.Visible;
                FadeIn(historyPanel);
            }
            return;
        }
        HideRecents();

        EmptyStateHeadlineText.Text = hasQuery
            ? Loc.F("No matching files or folders for \"{0}\"", ViewModel.Query.Trim())
            : Loc.T("Start typing to search files and folders");
        var canUndo = hasQuery && (ViewModel.CanRemoveQueryFilters || ViewModel.CanClearDateFilter
            || ViewModel.CanClearFileTypeFilter || ViewModel.CanSearchAllLocations);
        EmptyStateSubtitleText.Text = !hasQuery
            ? Loc.T("Instant local SQLite FTS5 search across all enabled locations.")
            : canUndo
                ? Loc.T("A filter may be hiding it. Try without:")
                : Loc.T("Try a different keyword, part number, or switch 'Search in' scope.");
        EmptyStateHintsPanel.Visibility = hasQuery ? Visibility.Collapsed : Visibility.Visible;
        EmptyStateSearchIcon.Visibility = hasQuery ? Visibility.Collapsed : Visibility.Visible;
        EmptyStateNoResultsIcon.Visibility = hasQuery ? Visibility.Visible : Visibility.Collapsed;
        NoResultsActionsPanel.Visibility = canUndo ? Visibility.Visible : Visibility.Collapsed;
        RemoveQueryFiltersButton.Visibility = ViewModel.CanRemoveQueryFilters ? Visibility.Visible : Visibility.Collapsed;
        ClearDateFilterButton.Visibility = ViewModel.CanClearDateFilter ? Visibility.Visible : Visibility.Collapsed;
        ClearFileTypeButton.Visibility = ViewModel.CanClearFileTypeFilter ? Visibility.Visible : Visibility.Collapsed;
        SearchAllLocationsButton.Visibility = ViewModel.CanSearchAllLocations ? Visibility.Visible : Visibility.Collapsed;
        if (EmptyStatePanel.Visibility != Visibility.Visible)
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            FadeIn(EmptyStatePanel);
        }
    }

    // ---- No-results actions: undo one filter, then keep typing in the search box ----
    private void RemoveQueryFiltersButton_Click(object sender, RoutedEventArgs e) => AfterNoResultsAction(ViewModel.RemoveQueryFilters);
    private void ClearDateFilterButton_Click(object sender, RoutedEventArgs e) => AfterNoResultsAction(() =>
    {
        // Keep the "Any time" dropdown in step with the view model
        ViewModel.ClearDateFilter();
        ModifiedAnyItem.IsChecked = true;
        ModifiedDropDownText.Text = ModifiedAnyItem.Text;
    });
    // Also unchecks the side-panel type boxes, so a later checkbox click can't bring the old types back
    private void ClearFileTypeButton_Click(object sender, RoutedEventArgs e) => AfterNoResultsAction(() => ResetFileTypeFilterButton_Click(sender, e));
    private void SearchAllLocationsButton_Click(object sender, RoutedEventArgs e) => AfterNoResultsAction(ViewModel.SearchAllLocations);

    /// <summary>The shortcuts list is reference only: typing goes back to the search box.</summary>
    private void ShortcutsFlyout_Closed(object sender, object e)
    {
        if (_isLauncherVisible)
        {
            SearchInputBox.Focus(FocusState.Programmatic);
        }
    }

    private void AfterNoResultsAction(Action action)
    {
        action();
        SearchInputBox.Focus(FocusState.Programmatic);
        SearchInputBox.SelectionStart = SearchInputBox.Text.Length;
    }

    /// <summary>True while the results list is the visible state (see the fade in UpdateEmptyStateVisibility).</summary>
    private bool _resultsStateShown;

    private void HideRecents(UIElement? except = null)
    {
        if (!ReferenceEquals(except, RecentSearchesPanel) && RecentSearchesPanel.Visibility == Visibility.Visible)
        {
            ViewModel.SelectedRecentSearch = null;
            RecentSearchesPanel.Visibility = Visibility.Collapsed;
        }
        if (!ReferenceEquals(except, RecentFilesPanel) && RecentFilesPanel.Visibility == Visibility.Visible)
        {
            ViewModel.SelectedRecentFile = null;
            RecentFilesPanel.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Short 150ms fade when the launcher switches between Recent / empty / results —
    /// opacity only, no translate, so there is no layout jump.
    /// </summary>
    private static void FadeIn(UIElement element)
    {
        if (!Motion.Enabled)
        {
            element.Opacity = 1;
            return;
        }
        var animation = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(150)),
            EasingFunction = new ExponentialEase { Exponent = 4, EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animation, element);
        Storyboard.SetTargetProperty(animation, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        storyboard.Begin();
    }

    private void ApplyPresentationLayout(PresentationMode mode)
    {
        StopWindowBoundsAnimation();
        _displayedLayout = mode;
        _syncingLayoutChoice = true;
        LayoutComboBox.SelectedIndex = (int)mode;
        _syncingLayoutChoice = false;
        // The header button shows the CURRENT layout (like the theme button); its menu ticks it
        LayoutToggleIcon.Glyph = mode switch
        {
            PresentationMode.RightDrawer => "",
            PresentationMode.TopBar => "",
            _ => ""
        };
        LayoutLauncherItem.IsChecked = mode == PresentationMode.Windows11Launcher;
        LayoutDrawerItem.IsChecked = mode == PresentationMode.RightDrawer;
        LayoutTopBarItem.IsChecked = mode == PresentationMode.TopBar;
        double companionExtraDips = _isCompanionOpen ? 330.0 : 0.0;
        var rect = ComputeTargetWindowRect(mode, companionExtraDips);
        _appWindow.MoveAndResize(rect);
    }

    private RectInt32 ComputeTargetWindowRect(PresentationMode mode, double companionExtraDips)
    {
        companionExtraDips += PeekExtraDips; // the pinned 3D peek panel widens the window too
        // Open on the display where the cursor currently is (multi-monitor support)
        var displayArea = GetCursorPos(out var cursorPos)
            ? DisplayArea.GetFromPoint(new PointInt32(cursorPos.X, cursorPos.Y), DisplayAreaFallback.Nearest)
            : DisplayArea.GetFromWindowId(_appWindow.Id, DisplayAreaFallback.Primary);
        var workArea = displayArea.WorkArea;

        // Account for display DPI scaling since AppWindow.MoveAndResize uses physical screen pixels
        uint dpi = GetDpiForWindow(_hwnd);
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        int width, height;
        if (mode == PresentationMode.Windows11Launcher)
        {
            width = Math.Min(workArea.Width - 48, (int)Math.Round((900.0 + companionExtraDips) * scale));
            height = Math.Min(workArea.Height - 48, (int)Math.Round(760 * scale));
        }
        else if (mode == PresentationMode.TopBar)
        {
            // A wide bar across the top, like the taskbar's search moved up; capped so result rows stay readable
            width = Math.Min(workArea.Width - 32, (int)Math.Round((1180.0 + companionExtraDips) * scale));
            height = Math.Min(workArea.Height - 24, (int)Math.Round(760 * scale));
        }
        else
        {
            width = Math.Min(workArea.Width - 32, (int)Math.Round((780.0 + companionExtraDips) * scale));
            int margin = (int)Math.Round(14 * scale);
            height = Math.Max((int)Math.Round(640 * scale), workArea.Height - (margin * 2));
        }

        // Free-move / native chrome: keep the panel where (and how big) the user left it
        if (TryGetCustomWindowRect(width, height, out var customRect))
        {
            return customRect;
        }

        if (mode == PresentationMode.Windows11Launcher)
        {
            int x = workArea.X + (workArea.Width - width) / 2;
            int bottomMargin = (int)Math.Round(14 * scale);
            int y = Math.Max(workArea.Y + 16, workArea.Y + workArea.Height - height - bottomMargin);
            return new RectInt32(x, y, width, height);
        }
        else if (mode == PresentationMode.TopBar)
        {
            int x = workArea.X + (workArea.Width - width) / 2;
            int y = workArea.Y + (int)Math.Round(10 * scale);
            return new RectInt32(x, y, width, height);
        }
        else
        {
            int margin = (int)Math.Round(14 * scale);
            int x = workArea.X + workArea.Width - width - margin;
            int y = workArea.Y + margin;
            return new RectInt32(x, y, width, height);
        }
    }

    /// <summary>
    /// Returns the user-dragged window rect clamped to the nearest display work area,
    /// or false when free-move/native chrome is off, no position was saved, or the saved
    /// spot is no longer visible on any connected monitor. In native-chrome mode the
    /// persisted size is restored too; the companion panel then grows inside the window.
    /// </summary>
    private bool TryGetCustomWindowRect(int defaultWidth, int defaultHeight, out RectInt32 rect)
    {
        rect = default;
        var settings = _settingsService.Current;
        bool nativeChrome = settings.UseNativeWindowChrome;
        if ((!nativeChrome && !settings.AllowWindowFreeMove) ||
            settings.CustomWindowX is null || settings.CustomWindowY is null)
        {
            return false;
        }

        int width = defaultWidth;
        int height = defaultHeight;
        if (nativeChrome && settings.CustomWindowWidth is int sw && settings.CustomWindowHeight is int sh)
        {
            width = Math.Max(200, sw);
            height = Math.Max(200, sh);
        }

        int savedX = settings.CustomWindowX.Value;
        int savedY = settings.CustomWindowY.Value;

        var displayArea = DisplayArea.GetFromPoint(
            new PointInt32(savedX + (width / 2), savedY + (height / 2)), DisplayAreaFallback.Nearest);
        var wa = displayArea.WorkArea;

        // Ignore the saved spot when it would be completely off-screen (e.g. monitor unplugged)
        bool intersects = savedX < wa.X + wa.Width && savedX + width > wa.X &&
                          savedY < wa.Y + wa.Height && savedY + height > wa.Y;
        if (!intersects)
        {
            return false;
        }

        if (nativeChrome)
        {
            // Normal-window behavior: keep at least a visible sliver on screen (like Explorer)
            const int minVisible = 80;
            int cx = Math.Clamp(savedX, wa.X + minVisible - width, wa.X + wa.Width - minVisible);
            int cy = Math.Clamp(savedY, wa.Y, wa.Y + wa.Height - minVisible);
            rect = new RectInt32(cx, cy, width, height);
        }
        else
        {
            int cx = Math.Clamp(savedX, wa.X, Math.Max(wa.X, wa.X + wa.Width - width));
            int cy = Math.Clamp(savedY, wa.Y, Math.Max(wa.Y, wa.Y + wa.Height - height));
            rect = new RectInt32(cx, cy, width, height);
        }

        return true;
    }

    public void ActivateLauncherImmediate()
    {
        bool nativeChrome = _settingsService.Current.UseNativeWindowChrome;
        bool wasVisible = _isLauncherVisible;

        // Zero network I/O on launcher activation (Rules v4 Section 12 & 23)
        ApplyPresentationLayout(ViewModel.CurrentPresentationMode);
        ViewModel.RefreshFreshness(); // in-memory only: re-renders "synced N min ago"

        if (nativeChrome && !wasVisible)
        {
            // Composited-but-invisible show: the surface is presented while the whole
            // window is still fully transparent, so it can never flash unpainted white
            long exStyle = GetWindowLongPtr(_hwnd, GWL_EXSTYLE);
            if ((exStyle & WS_EX_LAYERED) == 0)
            {
                SetWindowLongPtr(_hwnd, GWL_EXSTYLE, exStyle | WS_EX_LAYERED);
            }
            SetLayeredWindowAttributes(_hwnd, 0, 1, LWA_ALPHA);
        }

        _appWindow.Show();
        _isLauncherVisible = true;
        Activate();
        SetForegroundWindow(_hwnd);

        if (nativeChrome)
        {
            if (!wasVisible)
            {
                FadeNativeWindowIn();
            }
        }
        else
        {
            PlayPresentationEntranceStoryboard(ViewModel.CurrentPresentationMode);
        }

        DispatcherQueue.TryEnqueue(() =>
        {
            SearchInputBox.Focus(FocusState.Programmatic);
            SearchInputBox.SelectAll();
        });
    }

    /// <summary>
    /// Ramps the layered window alpha 1 → 255 over a handful of compositor frames.
    /// The surface is already presented before the first visible frame, so the
    /// unpainted-white frame can never reach the screen.
    /// </summary>
    private void FadeNativeWindowIn()
    {
        int step = 0;
        EventHandler<object>? handler = null;
        handler = (_, _) =>
        {
            step++;
            byte alpha = (byte)Math.Min(255, 1 + (step * 40));
            SetLayeredWindowAttributes(_hwnd, 0, alpha, LWA_ALPHA);
            if (alpha >= 255)
            {
                CompositionTarget.Rendering -= handler;
            }
        };
        CompositionTarget.Rendering += handler;
    }

    private void StopPresentationStoryboards()
    {
        Windows11LauncherEntranceStoryboard.Stop();
        RightDrawerEntranceStoryboard.Stop();
        TopBarEntranceStoryboard.Stop();
        Windows11LauncherExitStoryboard.Stop();
        RightDrawerExitStoryboard.Stop();
        TopBarExitStoryboard.Stop();
    }

    private void PlayPresentationEntranceStoryboard(PresentationMode mode)
    {
        // Native-chrome windows behave like normal app windows: they just appear.
        // Fading RootGrid in would briefly reveal the unpainted (white) client area.
        // Windows "Animation effects" off → appear instantly too.
        if (_settingsService.Current.UseNativeWindowChrome || !Motion.Enabled)
        {
            // Stop the exit storyboards too: they hold Opacity 0 / the offset after an
            // animated hide, and a held animation outranks the local values set below.
            StopPresentationStoryboards();
            RootGrid.Opacity = 1;
            RootGridTranslateTransform.X = 0;
            RootGridTranslateTransform.Y = 0;
            return;
        }

        try
        {
            StopPresentationStoryboards();

            (mode switch
            {
                PresentationMode.Windows11Launcher => Windows11LauncherEntranceStoryboard,
                PresentationMode.TopBar => TopBarEntranceStoryboard,
                _ => RightDrawerEntranceStoryboard
            }).Begin();
        }
        catch
        {
            RootGrid.Opacity = 1;
            RootGridTranslateTransform.X = 0;
            RootGridTranslateTransform.Y = 0;
        }
    }

    public async void OpenLocationsSettingsImmediate()
    {
        ActivateLauncherImmediate();
        if (!ViewModel.IsSettingsOpen)
        {
            ViewModel.ToggleSettingsView();
        }

        await RootManagement.LoadRootsAsync();
        SearchResultsPanel.Visibility = Visibility.Collapsed;
        RootSettingsPanel.Visibility = Visibility.Visible;
        SyncViewSelector();
    }

    public void HideLauncher()
    {
        ClosePeekFlyout();
        if (!_isLauncherVisible)
        {
            _appWindow.Hide();
            return;
        }

        _isLauncherVisible = false;
        _layoutTransitionTarget = null; // a layout switch in flight just ends hidden

        // Native-chrome windows hide instantly — no exit fade over an unpainted surface;
        // so does everything when Windows "Animation effects" is off.
        if (_settingsService.Current.UseNativeWindowChrome || !Motion.Enabled)
        {
            _appWindow.Hide();
            RootGrid.Opacity = 1;
            RootGridTranslateTransform.X = 0;
            RootGridTranslateTransform.Y = 0;
            return;
        }

        try
        {
            StopPresentationStoryboards();

            // Commit visible state before starting inverse exit Storyboard
            RootGrid.Opacity = 1;
            RootGridTranslateTransform.X = 0;
            RootGridTranslateTransform.Y = 0;

            (ViewModel.CurrentPresentationMode switch
            {
                PresentationMode.Windows11Launcher => Windows11LauncherExitStoryboard,
                PresentationMode.TopBar => TopBarExitStoryboard,
                _ => RightDrawerExitStoryboard
            }).Begin();
        }
        catch
        {
            _appWindow.Hide();
        }
    }

    private PresentationMode _displayedLayout;
    private PresentationMode? _layoutTransitionTarget;

    private void BeginLayoutTransition(PresentationMode target)
    {
        ClosePeekFlyout();
        _layoutTransitionTarget = target;
        StopPresentationStoryboards();
        RootGrid.Opacity = 1;
        RootGridTranslateTransform.X = 0;
        RootGridTranslateTransform.Y = 0;
        (_displayedLayout switch
        {
            PresentationMode.Windows11Launcher => Windows11LauncherExitStoryboard,
            PresentationMode.TopBar => TopBarExitStoryboard,
            _ => RightDrawerExitStoryboard
        }).Begin(); // Completed → PresentationExitStoryboard_Completed finishes the switch
    }

    private void PresentationExitStoryboard_Completed(object sender, object e)
    {
        if (_layoutTransitionTarget is { } target)
        {
            _layoutTransitionTarget = null;
            if (_isLauncherVisible)
            {
                ApplyPresentationLayout(target);
                PlayPresentationEntranceStoryboard(target);
                return;
            }
        }

        if (_isLauncherVisible)
        {
            // Window was re-activated while the exit animation was playing
            return;
        }

        _appWindow.Hide();
        RootGrid.Opacity = 1;
        RootGridTranslateTransform.X = 0;
        RootGridTranslateTransform.Y = 0;
    }

    private void OnWindowActivated(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs args)
    {
        // DWM re-evaluates accent-colored captions on activation changes — re-assert ours
        if (args.WindowActivationState != WindowActivationState.Deactivated)
        {
            ApplyTitlebarTheme();
        }

        // Same behavior as Windows 11 Start / Search panels: clicking anywhere outside hides it.
        // Skipped when the standard window frame is on — the panel behaves like a normal app window.
        if (args.WindowActivationState == WindowActivationState.Deactivated &&
            _isLauncherVisible &&
            !_settingsService.Current.UseNativeWindowChrome &&
            !_settingsService.Current.KeepPanelOpen &&
            !_isPickingFolder)
        {
            // Moving to the preview window keeps the launcher; anywhere else hides it
            HideLauncherIfFocusLeftBoth();
        }
    }

    public void ExitApplication()
    {
        _allowProcessExit = true;
        Close();
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_allowProcessExit)
        {
            args.Cancel = true;
            HideLauncher();
        }
    }

    private void OnGlobalHotkeyPressed(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isLauncherVisible)
            {
                HideLauncher();
            }
            else
            {
                ActivateLauncherImmediate();
            }
        });
    }

    private void OnSecondInstanceActivated(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(ActivateLauncherImmediate);
    }

    private bool _isWindowDragging;
    private uint _dragPointerId;
    private PointInt32 _dragStartCursor;
    private PointInt32 _dragStartWindowPos;

    /// <summary>
    /// Any pointer press on a non-interactive area (header band, footer, margins, empty
    /// space) starts a window drag when "Movable panel" is enabled. The pointer is
    /// captured so PointerMoved/Released keep flowing to RootGrid until release.
    /// </summary>
    private void RootGrid_DragPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_settingsService.Current.AllowWindowFreeMove)
        {
            return;
        }

        var point = e.GetCurrentPoint(RootGrid);
        if (!point.Properties.IsLeftButtonPressed || !GetCursorPos(out var cursor))
        {
            return;
        }

        _isWindowDragging = true;
        _dragPointerId = e.Pointer.PointerId;
        _dragStartCursor = new PointInt32(cursor.X, cursor.Y);
        _dragStartWindowPos = _appWindow.Position;
        RootGrid.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void RootGrid_DragPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isWindowDragging || e.Pointer.PointerId != _dragPointerId)
        {
            return;
        }

        if (!GetCursorPos(out var cursor))
        {
            return;
        }

        _appWindow.Move(new PointInt32(
            _dragStartWindowPos.X + (cursor.X - _dragStartCursor.X),
            _dragStartWindowPos.Y + (cursor.Y - _dragStartCursor.Y)));
    }

    private void RootGrid_DragPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isWindowDragging || e.Pointer.PointerId != _dragPointerId)
        {
            return;
        }

        _isWindowDragging = false;
        SaveCurrentWindowPosition();
    }

    private void RootGrid_DragPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId == _dragPointerId)
        {
            _isWindowDragging = false;
        }
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        // DWM can re-apply the accent color to the caption whenever the frame,
        // presenter, visibility, or z-order changes — re-apply our caption colors
        // (cheap DwmSetWindowAttribute calls, no-ops when native chrome is off).
        ApplyTitlebarTheme();

        var settings = _settingsService.Current;
        if (!settings.AllowWindowFreeMove && !settings.UseNativeWindowChrome)
        {
            return;
        }

        if (!args.DidPositionChange &&
            !(args.DidSizeChange && settings.UseNativeWindowChrome))
        {
            return;
        }

        // Debounce: save the final resting position ~500 ms after the last move
        _positionSaveTimer ??= DispatcherQueue.CreateTimer();
        _positionSaveTimer.Stop();
        _positionSaveTimer.Interval = TimeSpan.FromMilliseconds(500);
        _positionSaveTimer.IsRepeating = false;
        _positionSaveTimer.Tick -= PositionSaveTimer_Tick;
        _positionSaveTimer.Tick += PositionSaveTimer_Tick;
        _positionSaveTimer.Start();
    }

    private void PositionSaveTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        SaveCurrentWindowPosition();
    }

    private void SaveCurrentWindowPosition()
    {
        var settings = _settingsService.Current;
        if (!settings.AllowWindowFreeMove && !settings.UseNativeWindowChrome)
        {
            return;
        }

        var pos = _appWindow.Position;
        settings.CustomWindowX = pos.X;
        settings.CustomWindowY = pos.Y;

        if (settings.UseNativeWindowChrome)
        {
            var size = _appWindow.Size;
            settings.CustomWindowWidth = size.Width;
            settings.CustomWindowHeight = size.Height;
        }

        _settingsService.Save();
    }

    private void FreeMoveToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings)
        {
            return;
        }

        var enabled = FreeMoveToggleSwitch.IsOn;
        _settingsService.Current.AllowWindowFreeMove = enabled;
        if (!enabled)
        {
            _settingsService.Current.CustomWindowX = null;
            _settingsService.Current.CustomWindowY = null;
        }

        _settingsService.Save();
        UpdateFreeMoveUi();

        if (!enabled && _isLauncherVisible)
        {
            ApplyPresentationLayout(ViewModel.CurrentPresentationMode);
        }
    }

    private void ResetWindowPositionButton_Click(object sender, RoutedEventArgs e)
    {
        _settingsService.Current.CustomWindowX = null;
        _settingsService.Current.CustomWindowY = null;
        _settingsService.Current.CustomWindowWidth = null;
        _settingsService.Current.CustomWindowHeight = null;
        _settingsService.Save();

        if (_isLauncherVisible)
        {
            ApplyPresentationLayout(ViewModel.CurrentPresentationMode);
        }
    }

    private void NativeChromeToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings)
        {
            return;
        }

        _settingsService.Current.UseNativeWindowChrome = NativeChromeToggleSwitch.IsOn;
        _settingsService.Save();

        ConfigureWindowChrome();

        if (_isLauncherVisible)
        {
            ApplyPresentationLayout(ViewModel.CurrentPresentationMode);
        }
    }

    private void UpdateFreeMoveUi()
    {
        var enabled = _settingsService.Current.AllowWindowFreeMove;
        FreeMoveToggleSwitch.IsOn = enabled;
        ResetWindowPositionButton.IsEnabled = enabled;
        DragGripIndicator.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(HeaderDragBand, enabled ? "Drag to move the panel" : null);
        ToolTipService.SetToolTip(FooterDragArea, enabled ? "Drag to move the panel" : null);
    }

    private void ToggleCompanionPanelButton_Click(object sender, RoutedEventArgs e)
    {
        bool nextOpen = !_isCompanionOpen;
        _settingsService.Current.CompanionPanelOpen = nextOpen;
        _settingsService.Save();
        SetCompanionPanelVisible(nextOpen, updateWindowBounds: true);
    }

    private void FileTypeFilterCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is null)
        {
            return;
        }

        var combined = SearchFileTypeFilter.All;
        if (FilterFoldersCheck.IsChecked == true) combined |= SearchFileTypeFilter.FoldersOnly;
        if (FilterPhotosCheck.IsChecked == true) combined |= SearchFileTypeFilter.Photos;
        if (FilterCadCheck.IsChecked == true) combined |= SearchFileTypeFilter.CadDrawings;
        if (Filter3DCheck.IsChecked == true) combined |= SearchFileTypeFilter.ThreeDModels;
        if (FilterPdfCheck.IsChecked == true) combined |= SearchFileTypeFilter.Pdf;
        if (FilterOfficeCheck.IsChecked == true) combined |= SearchFileTypeFilter.Office;

        ViewModel.SetFileTypeFilter(combined);
    }

    private void ResetFileTypeFilterButton_Click(object sender, RoutedEventArgs e)
    {
        FilterFoldersCheck.IsChecked = false;
        FilterPhotosCheck.IsChecked = false;
        FilterCadCheck.IsChecked = false;
        Filter3DCheck.IsChecked = false;
        FilterPdfCheck.IsChecked = false;
        FilterOfficeCheck.IsChecked = false;

        ViewModel?.SetFileTypeFilter(SearchFileTypeFilter.All);
    }

    private void GlobalExclusions_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isApplyingSettings || ViewModel is null)
        {
            return;
        }

        var exts = GlobalExcludedExtensionsBox.Text?.Trim() ?? string.Empty;
        var prefixes = GlobalExcludedPrefixesBox.Text?.Trim() ?? string.Empty;
        _settingsService.Current.GlobalExcludedExtensions = exts;
        _settingsService.Current.GlobalExcludedPrefixes = prefixes;
        _settingsService.Save();

        ViewModel.SetGlobalExclusions(exts, prefixes);
    }

    private void QuickExcludeSidecarsButton_Click(object sender, RoutedEventArgs e)
    {
        var current = SearchRoot.ParseExtensionList(GlobalExcludedExtensionsBox.Text);
        current.Add(".xmp");
        current.Add(".bak");
        current.Add(".dwl");
        current.Add(".dwl2");
        GlobalExcludedExtensionsBox.Text = string.Join(", ", current);
    }

    private void QuickExcludeThumbPrefixesButton_Click(object sender, RoutedEventArgs e)
    {
        var current = new HashSet<string>(SearchRoot.ParsePrefixList(GlobalExcludedPrefixesBox.Text), StringComparer.OrdinalIgnoreCase)
        {
            "_med_",
            "_sml_"
        };
        GlobalExcludedPrefixesBox.Text = string.Join(", ", current);
    }

    private void ClearGlobalExclusionsButton_Click(object sender, RoutedEventArgs e)
    {
        GlobalExcludedExtensionsBox.Text = string.Empty;
        GlobalExcludedPrefixesBox.Text = string.Empty;
    }

    private void MaxResultsComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isApplyingSettings || ViewModel is null ||
            MaxResultsComboBox.SelectedItem is not ComboBoxItem { Tag: string tagStr } ||
            !int.TryParse(tagStr, out int limit))
        {
            return;
        }

        _settingsService.Current.MaxResultsLimit = limit;
        _settingsService.Save();
        ViewModel.SetResultLimit(limit);
    }

    private void ThumbnailModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isApplyingSettings || ViewModel is null ||
            ThumbnailModeComboBox.SelectedItem is not ComboBoxItem { Tag: string modeStr })
        {
            return;
        }

        _settingsService.Current.ThumbnailMode = modeStr;
        _settingsService.Save();
        ShellThumbnailService.ThumbnailMode = modeStr;
        ShellThumbnailService.ClearCache();
        _ = ViewModel.ExecuteSearchImmediateAsync();
    }

    private void SyncIntervalComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isApplyingSettings || RootManagement is null ||
            SyncIntervalComboBox.SelectedItem is not ComboBoxItem { Tag: string minStr } ||
            !int.TryParse(minStr, out int minutes))
        {
            return;
        }

        _settingsService.Current.PeriodicSyncMinutes = minutes;
        _settingsService.Save();
        RootManagement.UpdatePeriodicSyncInterval(minutes);
    }

    private async void OptimizeIndexButton_Click(object sender, RoutedEventArgs e)
    {
        OptimizeIndexButton.IsEnabled = false;
        try
        {
            var (totalItems, sizeMb) = await RootManagement.OptimizeDatabaseAsync();
            ViewModel.StatusText = Loc.F("Optimized FTS5 index: {0} items · {1} MB", totalItems.ToString("N0"), sizeMb.ToString("0.1"));
        }
        finally
        {
            OptimizeIndexButton.IsEnabled = true;
        }
    }

    private void ThemeMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string theme })
        {
            return;
        }
        _settingsService.Current.Theme = theme;
        _settingsService.Save();
        ApplyAppTheme(theme);
    }

    /// <summary>
    /// "System" = ElementTheme.Default, which follows Windows live (the Application has
    /// no RequestedTheme, so a Windows light/dark switch re-themes the app instantly).
    /// </summary>
    private void ApplyAppTheme(string? theme)
    {
        RootGrid.RequestedTheme = theme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        (theme switch
        {
            "Light" => ThemeLightItem,
            "Dark" => ThemeDarkItem,
            _ => ThemeSystemItem
        }).IsChecked = true;
        ThemeButtonIcon.Glyph = theme switch
        {
            "Light" => "\uE706", // sun
            "Dark" => "\uE708",  // moon
            _ => "\uE793"        // system (half circle)
        };
        ApplyTitlebarTheme();
        _preview?.ApplyTheme(PreviewWindow.ThemeFromSetting(theme));
    }

    private void HotkeyComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isApplyingSettings || HotkeyComboBox.SelectedItem is not HotkeyPreset preset)
        {
            return;
        }

        _settingsService.Current.Hotkey = preset.DisplayName;
        _settingsService.Save();

        if (!_hotkeyService.UpdateHotkey(preset.Modifiers, preset.VirtualKey))
        {
            ViewModel.StatusText = Loc.F("Hotkey '{0}' is already in use by another app", preset.DisplayName);
        }
        else
        {
            ViewModel.StatusText = Loc.F("Hotkey set to {0}", preset.DisplayName);
        }
    }

    private bool _syncingLayoutChoice;

    private void LayoutComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingLayoutChoice || _isApplyingSettings || LayoutComboBox.SelectedItem is not ComboBoxItem { Tag: string tag })
        {
            return;
        }
        ScheduleLayoutSwitch(LayoutFromTag(tag));
    }

    private PresentationMode? _layoutChosenInMenu;

    private void LayoutMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag })
        {
            _layoutChosenInMenu = LayoutFromTag(tag);
        }
    }

    // Only once the menu is gone: moving the window under an open MenuFlyout broke later menus
    private void LayoutMenu_Closed(object sender, object e)
    {
        if (_layoutChosenInMenu is { } mode)
        {
            _layoutChosenInMenu = null;
            if (mode != ViewModel.CurrentPresentationMode)
            {
                ScheduleLayoutSwitch(mode);
            }
        }
    }

    private static PresentationMode LayoutFromTag(string tag) => tag switch
    {
        "Drawer" => PresentationMode.RightDrawer,
        "TopBar" => PresentationMode.TopBar,
        _ => PresentationMode.Windows11Launcher
    };

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _layoutSwitchTimer;
    private PresentationMode _pendingLayout;

    /// <summary>
    /// Switches layout a moment after the choice is made, so the click (or the Layout ComboBox popup)
    /// finishes before the window moves and resizes. The layout switch must not live inside a MenuFlyout:
    /// switching from there left every later menu in the window ignoring mouse clicks.
    /// </summary>
    private void ScheduleLayoutSwitch(PresentationMode mode)
    {
        _pendingLayout = mode;
        if (_layoutSwitchTimer is null)
        {
            _layoutSwitchTimer = DispatcherQueue.CreateTimer();
            _layoutSwitchTimer.Interval = TimeSpan.FromMilliseconds(250);
            _layoutSwitchTimer.IsRepeating = false;
            _layoutSwitchTimer.Tick += (_, _) => ViewModel.SetPresentationMode(_pendingLayout);
        }
        _layoutSwitchTimer.Stop();
        _layoutSwitchTimer.Start();
    }

    private async void ToggleSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ToggleSettingsView();
        if (ViewModel.IsSettingsOpen)
        {
            await RootManagement.LoadRootsAsync();
            SearchResultsPanel.Visibility = Visibility.Collapsed;
            RootSettingsPanel.Visibility = Visibility.Visible;
        }
        else
        {
            RootSettingsPanel.Visibility = Visibility.Collapsed;
            SearchResultsPanel.Visibility = Visibility.Visible;
            SearchInputBox.Focus(FocusState.Programmatic);
        }
        SyncViewSelector();
    }

    private void StartupToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        // The OneWay binding also raises Toggled; only a real change is written
        if (StartupToggleSwitch.IsOn != RootManagement.RunAtWindowsStartup)
        {
            RootManagement.SetRunAtWindowsStartup(StartupToggleSwitch.IsOn);
        }
    }

    private void AddLocationButton_Click(object sender, RoutedEventArgs e)
    {
        RootManagement.BeginAddRoot();
        _ = ShowRootEditorDialogAsync();
    }

    private void EditRootButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SearchRoot root })
        {
            RootManagement.BeginEditRoot(root);
            _ = ShowRootEditorDialogAsync();
        }
    }

    private bool _isRootEditorOpen;

    private async Task ShowRootEditorDialogAsync()
    {
        if (_isRootEditorOpen)
        {
            return;
        }
        _isRootEditorOpen = true;
        try
        {
            RootEditorDialog.XamlRoot = RootGrid.XamlRoot;
            RootEditorDialog.RequestedTheme = RootGrid.ActualTheme;
            RootEditorDialog.Title = RootManagement.EditorTitle;
            RootEditorDialog.PrimaryButtonText = Loc.T("Save");
            RootEditorDialog.CloseButtonText = Loc.T("Cancel");
            RootEditorErrorBar.IsOpen = false;
            // Exclusions stay folded for a new location; open them when editing one that has some
            RootEditorExclusionsExpander.IsExpanded =
                !string.IsNullOrWhiteSpace(RootManagement.EditorExcludedExtensions) ||
                !string.IsNullOrWhiteSpace(RootManagement.EditorExcludedPrefixes);
            RootEditorDialog.Opened += FocusNameOnOpen;
            await RootEditorDialog.ShowAsync();
        }
        catch (Exception ex)
        {
            App.Log.Write(Microsoft.Extensions.Logging.LogLevel.Warning, "Locations", "Location dialog failed", ex);
        }
        finally
        {
            RootEditorDialog.Opened -= FocusNameOnOpen;
            _isRootEditorOpen = false;
        }

        void FocusNameOnOpen(ContentDialog d, ContentDialogOpenedEventArgs a) =>
            (string.IsNullOrEmpty(RootManagement.EditorName) ? RootNameTextBox : RootPathTextBox).Focus(FocusState.Programmatic);
    }

    /// <summary>Save keeps the dialog open (with the reason) when validation or the save fails.</summary>
    private async void RootEditorDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            await RootManagement.SaveRootAsync();
            if (RootManagement.IsEditorVisible)
            {
                args.Cancel = true;
                RootEditorErrorBar.Message = RootManagement.FeedbackText;
                RootEditorErrorBar.IsOpen = true;
            }
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void RootEditorDialog_CloseButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args) =>
        RootManagement.CancelEdit();

    private bool _isPickingFolder;

    private async void BrowseRootFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FolderPicker
        {
            SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder
        };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, _hwnd);
        _isPickingFolder = true; // the picker takes focus: do not auto-hide the launcher meanwhile
        try
        {
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null)
            {
                return;
            }
            RootManagement.EditorPath = folder.Path;
            if (string.IsNullOrWhiteSpace(RootManagement.EditorName))
            {
                RootManagement.EditorName = folder.Name;
            }
        }
        catch (Exception ex)
        {
            App.Log.Write(Microsoft.Extensions.Logging.LogLevel.Warning, "Locations", "Folder picker failed", ex);
        }
        finally
        {
            _isPickingFolder = false;
            Activate();
        }
    }

    private async void RootEnabledToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        // Persist only a real change on the CURRENT item: Tag and DataContext must
        // agree (a recycled container with a stale Tag gets ignored), and the switch
        // must differ from the bound value (binding evals always match and are skipped)
        if (sender is ToggleSwitch { Tag: SearchRoot tag, DataContext: SearchRoot root } toggle
            && tag.Id == root.Id
            && toggle.IsOn != root.Enabled)
        {
            try
            {
                await RootManagement.SetRootEnabledAsync(root.Id, toggle.IsOn);
            }
            catch (Exception ex)
            {
                ViewModel.StatusText = Loc.F("Could not update location state: {0}", ex.Message);
            }
        }
    }

    private void OpenRootInExplorerMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SearchRoot root } && !string.IsNullOrWhiteSpace(root.Path))
        {
            ViewModel.OpenResultItem(new SearchResult
            {
                Id = 0,
                Name = root.Name,
                FullPath = root.Path,
                RootId = root.Id,
                RootName = root.Name,
                IsDirectory = true
            });
        }
    }

    private async void TestRootButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SearchRoot root })
        {
            await RootManagement.TestRootAsync(root);
        }
    }

    private async void SyncRootButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SearchRoot root })
        {
            await RootManagement.SynchronizeRootAsync(root);
        }
    }

    private async void RebuildRootButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SearchRoot root })
        {
            await RootManagement.RebuildRootAsync(root);
        }
    }

    private async void RemoveRootButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: SearchRoot root })
        {
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = Loc.F("Remove '{0}'?", root.Name),
            Content = Loc.T("This removes the location and its local index from Searchlight.\nFiles on the network or local disk are never deleted."),
            PrimaryButtonText = Loc.T("Remove"),
            CloseButtonText = Loc.T("Cancel"),
            DefaultButton = ContentDialogButton.Close
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await RootManagement.RemoveRootAsync(root);
        }
    }

    private void RootGrid_KeyDownCore(object sender, KeyRoutedEventArgs e)
    {
        TryHandleLauncherShortcut(e);
    }

    private bool TryHandleLauncherShortcut(KeyRoutedEventArgs e)
    {
        // Esc clears the query first (standard launcher behavior); hides only when
        // the search box is already empty
        if (e.Key == VirtualKey.Escape)
        {
            if (Environment.TickCount64 - _escapeDismissedAutocompleteAt < 500)
            {
                // The search box's Esc only hid the ghost text; the query stays.
                _escapeDismissedAutocompleteAt = long.MinValue / 2;
                e.Handled = true;
                return true;
            }
            if (!string.IsNullOrEmpty(SearchInputBox.Text))
            {
                SearchInputBox.Text = string.Empty;
                SearchInputBox.Focus(FocusState.Programmatic);
            }
            else
            {
                HideLauncher();
            }

            e.Handled = true;
            return true;
        }

        var ctrlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(CoreVirtualKeyStates.Down);
        var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down);
        var altDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
            .HasFlag(CoreVirtualKeyStates.Down);

        // Ctrl + Shift + B: the preview panel on the left, the mirror of Ctrl + B
        if (ctrlDown && shiftDown && !altDown && e.Key == VirtualKey.B)
        {
            TogglePeekPanelButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return true;
        }

        // Ctrl + B toggles the Settings & Filters Companion Side Panel from anywhere
        if (ctrlDown && !shiftDown && !altDown && e.Key == VirtualKey.B)
        {
            ToggleCompanionPanelButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
            return true;
        }

        // Don't intercept editing keys while the Locations settings panel is open
        if (ViewModel.IsSettingsOpen)
        {
            return false;
        }

        var src = e.OriginalSource as DependencyObject;

        // Let buttons, combo boxes, and the companion side panel keep their native Enter/arrow/editing behavior
        if (src is ButtonBase or ComboBox or ComboBoxItem ||
            IsDescendantOf(src, ScopeComboBox) ||
            IsDescendantOf(src, CompanionSidePanel))
        {
            return false;
        }

        var fromResults = src is not null &&
            (ReferenceEquals(src, ResultsListView) || IsDescendantOf(src, ResultsListView)
             || ReferenceEquals(src, GalleryGridView) || IsDescendantOf(src, GalleryGridView));

        if (ctrlDown && e.Key is >= VirtualKey.Number0 and <= VirtualKey.Number9)
        {
            int index = (int)e.Key - (int)VirtualKey.Number0;
            ViewModel.SelectScopeByShortcutIndex(index);
            e.Handled = true;
            return true;
        }

        // Alt + P: preview window (Explorer's preview-pane shortcut — Space is needed for typing)
        if (altDown && !ctrlDown && e.Key == VirtualKey.P && ViewModel.SelectedResult is not null)
        {
            ShowPreview(ViewModel.SelectedResult);
            e.Handled = true;
            return true;
        }

        if (ctrlDown && e.Key == VirtualKey.C && ViewModel.SelectedResult is not null)
        {
            if (shiftDown)
            {
                CopyPathToClipboard(ViewModel.SelectedResult);
                e.Handled = true;
                return true;
            }

            // Let the search TextBox keep its native Ctrl+C text copy
            if (!ReferenceEquals(src, SearchInputBox))
            {
                _ = CopyItemOrPathToClipboardAsync(ViewModel.SelectedResult);
                e.Handled = true;
                return true;
            }

            return false;
        }

        // Ctrl + D: star / unstar the selected result (like a browser bookmark)
        if (ctrlDown && !altDown && !shiftDown && e.Key == VirtualKey.D && ViewModel.SelectedResult is { } toStar)
        {
            ToggleFavorite(toStar);
            e.Handled = true;
            return true;
        }

        // Space in the results list (the search box needs it for typing): quick 3D peek
        if (fromResults && e.Key == VirtualKey.Space && !ctrlDown && !altDown && TryTogglePeekFromKeyboard())
        {
            e.Handled = true;
            return true;
        }

        switch (e.Key)
        {
            case VirtualKey.Down when !fromResults:
                ViewModel.MoveSelectionDown();
                ScrollSelectedIntoView();
                e.Handled = true;
                return true;

            case VirtualKey.Up when !fromResults:
                ViewModel.MoveSelectionUp();
                ScrollSelectedIntoView();
                e.Handled = true;
                return true;

            case VirtualKey.Enter:
                if (altDown && ViewModel.SelectedResult is not null)
                {
                    ViewModel.ShowResultItemProperties(ViewModel.SelectedResult);
                }
                else if (ctrlDown)
                {
                    ViewModel.RevealSelectedResultInExplorer();
                }
                else
                {
                    ViewModel.OpenSelectedResult();
                }
                e.Handled = true;
                return true;
        }

        return false;
    }

    private static bool IsDescendantOf(DependencyObject? child, DependencyObject root)
    {
        while (child is not null)
        {
            if (ReferenceEquals(child, root))
            {
                return true;
            }
            child = VisualTreeHelper.GetParent(child);
        }
        return false;
    }

    private void ScrollSelectedIntoView()
    {
        if (ViewModel.SelectedResult is not null)
        {
            ActiveResultsView.ScrollIntoView(ViewModel.SelectedResult);
        }
    }

    // Fires when Windows flips light/dark while we're in "System" theme mode —
    // keeps the native titlebar colors in sync without a restart.
    private void RootGrid_ActualThemeChanged(FrameworkElement sender, object args)
    {
        ApplyTitlebarTheme();
        ApplyWindowBackgroundBrush();
    }

    private nint _windowBackgroundBrush;

    /// <summary>
    /// Class background brush in the composed surface colour of the current theme. Win32
    /// paints it into client area that XAML has not drawn yet — WinUI 3 composition lags
    /// a window resize by a frame or more, which showed as a black strip while the side
    /// panel grew the window.
    /// </summary>
    private void ApplyWindowBackgroundBrush()
    {
        try
        {
            bool dark = RootGrid.ActualTheme == ElementTheme.Dark;
            var brush = CreateSolidBrush(WindowSurface.ToColorRef(WindowSurface.Background(dark)));
            if (brush == nint.Zero)
            {
                return;
            }
            SetClassLongPtr(_hwnd, GCLP_HBRBACKGROUND, brush);
            if (_windowBackgroundBrush != nint.Zero)
            {
                DeleteObject(_windowBackgroundBrush);
            }
            _windowBackgroundBrush = brush;
        }
        catch
        {
        }
    }

    private void ClearRecentButton_Click(object sender, RoutedEventArgs e)
        => ViewModel.ClearRecentSearches();

    private void RecentSearchesListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not RecentSearchEntry entry)
        {
            return;
        }
        ViewModel.UseRecentSearch(entry);
        SearchInputBox.Focus(FocusState.Programmatic);
        SearchInputBox.SelectAll(); // ready to refine or hit Enter — the Windows Search gesture
    }

    private void RecentSearchesListView_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Delete removes the selected recent item; Enter applies it
        if (e.Key == Windows.System.VirtualKey.Delete &&
            sender is ListView lv && lv.SelectedItem is RecentSearchEntry selected)
        {
            ViewModel.RemoveRecentSearch(selected.Query);
            e.Handled = true;
        }
    }

    private void RecentContextFlyout_Opening(object sender, object e) => UiTranslator.TranslateFlyout(sender as FlyoutBase);

    private void PinRecentItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: RecentSearchEntry entry })
        {
            ViewModel.TogglePinRecentSearch(entry);
        }
    }

    // Hover gets a noticeably lighter tint than the keyboard selection pill —
    // same distinction Windows Search makes between pointer-over and selected.
    private void RecentRow_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Grid row)
        {
            return;
        }
        row.Background = ThemeBrushes.SubtleTertiary(row);
        if (row.FindName("RemoveRecentButton") is Button remove)
        {
            remove.Visibility = Visibility.Visible;
        }
        if (row.FindName("PinRecentButton") is Button pin)
        {
            pin.Visibility = Visibility.Visible;
        }
        if (row.FindName("SearchHintText") is TextBlock hint)
        {
            hint.Visibility = Visibility.Visible;
        }
        if (row.FindName("RecentTimeText") is TextBlock time)
        {
            time.Visibility = Visibility.Collapsed; // hint + × take the timestamp's place
        }
    }

    private void RecentRow_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Grid row || row.DataContext is not RecentSearchEntry entry)
        {
            return;
        }
        row.Background = null;
        var keep = entry.IsSelected ? Visibility.Visible : Visibility.Collapsed;
        if (row.FindName("RemoveRecentButton") is Button remove)
        {
            remove.Visibility = keep;
        }
        if (row.FindName("PinRecentButton") is Button pin)
        {
            pin.Visibility = keep;
        }
        if (row.FindName("SearchHintText") is TextBlock hint)
        {
            hint.Visibility = keep;
        }
        if (row.FindName("RecentTimeText") is TextBlock time)
        {
            time.Visibility = entry.ShowTime ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private long _escapeDismissedAutocompleteAt = long.MinValue / 2;

    private void SearchInputBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (TryHandleAutocompleteKey(e))
        {
            return;
        }

        // Down from the empty box → drop into whichever history list is showing, first
        // item selected — the Windows Search keyboard gesture.
        if (e.Key != Windows.System.VirtualKey.Down || !string.IsNullOrEmpty(SearchInputBox.Text))
        {
            return;
        }

        ListView? target = RecentSearchesPanel.Visibility == Visibility.Visible && ViewModel.HasRecentSearches
            ? RecentSearchesListView
            : RecentFilesPanel.Visibility == Visibility.Visible && ViewModel.HasRecentFiles
                ? RecentFilesListView
                : null;
        if (target is null)
        {
            return;
        }

        target.SelectedIndex = 0;
        target.Focus(FocusState.Keyboard);
        e.Handled = true;
    }

    private void HistoryModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isApplyingSettings || HistoryModeComboBox.SelectedItem is not ComboBoxItem { Tag: string tag })
        {
            return;
        }
        ViewModel.HistoryMode = tag switch
        {
            "Files" => RecentHistoryMode.Files,
            "Off" => RecentHistoryMode.Off,
            _ => RecentHistoryMode.Searches
        }; // persists + switches the visible list immediately
        UpdateEmptyStateVisibility();
    }

    // ---- Side panel header: view switch, pin, ⋯ menu, ⓘ buttons ----

    private bool _syncingViewSelector;

    /// <summary>Selects Results or Locations in the header switch to match the main area.</summary>
    private void SyncViewSelector()
    {
        _syncingViewSelector = true;
        (ViewModel.IsSettingsOpen ? LocationsViewItem : ResultsViewItem).IsSelected = true;
        _syncingViewSelector = false;
    }

    private void ViewSelectorBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncingViewSelector)
        {
            return;
        }
        bool wantLocations = ReferenceEquals(sender.SelectedItem, LocationsViewItem);
        if (wantLocations != ViewModel.IsSettingsOpen)
        {
            ToggleSettingsButton_Click(sender, new RoutedEventArgs());
        }
    }

    private void PinPanelToggle_Click(object sender, RoutedEventArgs e)
    {
        bool pinned = PinPanelToggle.IsChecked == true;
        _settingsService.Current.KeepPanelOpen = pinned;
        _settingsService.Save();
        ApplyPinState(pinned);
    }

    /// <summary>Pinned: focus loss no longer hides the launcher, and it stops being always-on-top
    /// so it can sit next to other windows (Esc and the hotkey still hide it).</summary>
    private void ApplyPinState(bool pinned)
    {
        PinPanelToggle.IsChecked = pinned;
        PinPanelIcon.Glyph = pinned ? "\uE841" : "\uE718"; // pinned (filled) / pin
        ToolTipService.SetToolTip(PinPanelToggle, Loc.T(pinned
            ? "Pinned: the panel stays open when you click elsewhere"
            : "Keep the panel open when you click elsewhere"));
        if (_appWindow.Presenter is OverlappedPresenter presenter && !_settingsService.Current.UseNativeWindowChrome)
        {
            presenter.IsAlwaysOnTop = !pinned && _preview is not { IsShown: true };
        }
    }

    private void CollapseAllSectionsMenuItem_Click(object sender, RoutedEventArgs e)
    {
        foreach (var section in SidePanelSections())
        {
            section.IsExpanded = false;
        }
    }

    private void CheckUpdatesMenuItem_Click(object sender, RoutedEventArgs e)
    {
        AboutSection.IsExpanded = true; // the result line lives in About
        AboutSection.StartBringIntoView();
        CheckUpdatesButton_Click(sender, e);
    }

    /// <summary>ⓘ buttons: the tooltip shows on hover; click / Enter / touch opens the same text.</summary>
    private void InfoButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || ToolTipService.GetToolTip(button) is not string text)
        {
            return;
        }
        var flyout = new Flyout
        {
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 260, FontSize = 12 },
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom
        };
        flyout.ShowAt(button);
    }

    // ---- Inline autocomplete (ghost text) ----

    /// <summary>Tab / → (caret at end) accept the ghost text, Esc hides it. False = key acts as usual.</summary>
    private bool TryHandleAutocompleteKey(KeyRoutedEventArgs e)
    {
        if (AutocompleteGhostText.Visibility != Visibility.Visible || ViewModel.AutocompleteSuffix.Length == 0)
        {
            return false;
        }
        var caretAtEnd = SearchInputBox.SelectionLength == 0 && SearchInputBox.SelectionStart == SearchInputBox.Text.Length;
        switch (e.Key)
        {
            case VirtualKey.Tab when !IsModifierDown():
            case VirtualKey.Right when caretAtEnd && !IsModifierDown():
                if (ViewModel.AcceptAutocomplete())
                {
                    SearchInputBox.SelectionStart = SearchInputBox.Text.Length;
                    e.Handled = true;
                    return true;
                }
                return false;
            case VirtualKey.Escape:
                ViewModel.DismissAutocomplete();
                _escapeDismissedAutocompleteAt = Environment.TickCount64; // RootGrid's Esc handler sees handled events too
                e.Handled = true;
                return true;
            default:
                return false;
        }
    }

    private static bool IsModifierDown() =>
        InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down)
        || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down)
        || InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);

    /// <summary>Places the ghost text right after the last typed character; hidden when it would not fit.</summary>
    private void UpdateAutocompleteGhost()
    {
        var suffix = ViewModel.AutocompleteSuffix;
        var text = SearchInputBox.Text;
        var caretAtEnd = SearchInputBox.SelectionLength == 0 && SearchInputBox.SelectionStart == text.Length;
        if (suffix.Length == 0 || text.Length == 0 || !caretAtEnd
            || !string.Equals(text, ViewModel.Query, StringComparison.Ordinal))
        {
            AutocompleteGhostText.Visibility = Visibility.Collapsed;
            return;
        }
        try
        {
            var rect = SearchInputBox.GetRectFromCharacterIndex(text.Length - 1, trailingEdge: true);
            AutocompleteGhostText.Text = suffix;
            AutocompleteGhostText.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            // The caret rect is relative to the text area: add the TextBox padding/border, then map to the canvas.
            var x = rect.Right + SearchInputBox.Padding.Left + SearchInputBox.BorderThickness.Left + 1;
            var y = rect.Top + SearchInputBox.Padding.Top + SearchInputBox.BorderThickness.Top;
            var fits = x + AutocompleteGhostText.DesiredSize.Width
                <= SearchInputBox.ActualWidth - SearchInputBox.Padding.Right - 4;
            var at = SearchInputBox.TransformToVisual(AutocompleteGhostCanvas).TransformPoint(new Windows.Foundation.Point(x, y));
            Canvas.SetLeft(AutocompleteGhostText, at.X);
            Canvas.SetTop(AutocompleteGhostText, at.Y);
            AutocompleteGhostText.Visibility = fits ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            AutocompleteGhostText.Visibility = Visibility.Collapsed;
            System.Diagnostics.Trace.WriteLine($"[Autocomplete] ghost layout failed: {ex.Message}");
        }
    }

    /// <summary>Layout after the TextBox has re-rendered the new text (the caret rect lags one pass).</summary>
    private void QueueAutocompleteGhostUpdate()
    {
        if (ViewModel.AutocompleteSuffix.Length == 0)
        {
            AutocompleteGhostText.Visibility = Visibility.Collapsed; // hide at once
            return;
        }
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, UpdateAutocompleteGhost);
    }

#if DEBUG
    /// <summary>Smoke hook: types like a user (text set, caret at the end).</summary>
    internal void SmokeType(string text)
    {
        SearchInputBox.Text = text;
        SearchInputBox.SelectionStart = text.Length;
    }

    internal string SmokeGhostState() =>
        $"query='{SearchInputBox.Text}' ghost='{ViewModel.AutocompleteSuffix}' visible={AutocompleteGhostText.Visibility == Visibility.Visible} "
        + $"x={Canvas.GetLeft(AutocompleteGhostText):0.0} boxWidth={SearchInputBox.ActualWidth:0}";

    /// <summary>Smoke hook (SEARCHLIGHT_SMOKE_SHORTCUTS=1): opens the footer's shortcuts flyout for a screenshot.</summary>
    internal void SmokeOpenShortcuts() => ShortcutsButton.Flyout?.ShowAt(ShortcutsButton);
#endif

    private void AutocompleteToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings)
        {
            return;
        }
        ViewModel.AutocompleteEnabled = AutocompleteToggleSwitch.IsOn; // persists
    }

    private void SearchContentsToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings)
        {
            return;
        }
        ViewModel.SearchFileContents = SearchContentsToggleSwitch.IsOn; // persists, searches again
    }

    private void QuickStartToggleSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_isApplyingSettings)
        {
            return;
        }
        _settingsService.Current.ShowQuickStart = QuickStartToggleSwitch.IsOn;
        _settingsService.Save();
        UpdateEmptyStateVisibility(); // shows/hides the chips immediately
    }

    // ---- Side panel sections: remember which ones are open ----

    private IEnumerable<Expander> SidePanelSections() =>
        CompanionSidePanelBody.Children.OfType<Expander>().Where(e => e.Tag is string);

    private void SidePanelSection_Expanding(Expander sender, ExpanderExpandingEventArgs args) => SaveSidePanelSection(sender, open: true);

    private void SidePanelSection_Collapsed(Expander sender, ExpanderCollapsedEventArgs args) => SaveSidePanelSection(sender, open: false);

    private void SaveSidePanelSection(Expander section, bool open)
    {
        if (_isApplyingSettings || section.Tag is not string key)
        {
            return;
        }
        var openSections = _settingsService.Current.SidePanelOpenSections;
        var alreadyListed = openSections.Any(s => string.Equals(s, key, StringComparison.OrdinalIgnoreCase));
        if (open == alreadyListed) // no change (e.g. Expander firing during XAML load)
        {
            return;
        }
        if (open)
        {
            openSections.Add(key);
        }
        else
        {
            openSections.RemoveAll(s => string.Equals(s, key, StringComparison.OrdinalIgnoreCase));
        }
        _settingsService.Save();
    }

    private void RecentFilesListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SearchResult file && !TryPeekInsteadOfOpen((ListViewBase)sender, file))
        {
            ViewModel.OpenResultItem(file);
        }
    }

    private void RecentFilesListView_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Delete && ViewModel.SelectedRecentFile is { } selected)
        {
            ViewModel.RemoveRecentFile(selected);
            e.Handled = true;
        }
    }

    private void ClearRecentFilesButton_Click(object sender, RoutedEventArgs e)
        => ViewModel.ClearRecentFiles();

    private void ContextMenuRemoveFromRecent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: SearchResult result })
        {
            ViewModel.RemoveRecentFile(result);
        }
    }

    // ---- Preview window (Alt+P / context menu / follow selection) ----

    /// <summary>Supplied by App, which owns the single preview window (created on first use).</summary>
    public Func<PreviewWindow>? PreviewWindowFactory { get; set; }

    private PreviewWindow? _preview;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _followTimer;

    private void ContextMenuPreview_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SearchResult result })
        {
            ShowPreview(result);
        }
    }

    /// <summary>Explicit user action: the preview may read the file. Focus stays in the launcher.</summary>
    private void ShowPreview(SearchResult result)
    {
        var preview = EnsurePreviewWindow();
        if (preview is null)
        {
            return;
        }

        // A topmost launcher would cover a maximized preview
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = false;
        }
        preview.ShowFor(result, activate: false);
    }

    private PreviewWindow? EnsurePreviewWindow()
    {
        if (_preview is not null || PreviewWindowFactory is null)
        {
            return _preview;
        }

        _preview = PreviewWindowFactory();
        _preview.LauncherBounds = () => _isLauncherVisible
            ? new Searchlight.Core.Preview.PixelRect(_appWindow.Position.X, _appWindow.Position.Y, _appWindow.Size.Width, _appWindow.Size.Height)
            : null;
        _preview.Hidden += (_, _) =>
        {
            _followTimer?.Stop();
            if (_appWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsAlwaysOnTop = !_settingsService.Current.UseNativeWindowChrome && !_settingsService.Current.KeepPanelOpen;
            }
        };
        // Focus moving from the preview to another app hides the launcher too (focus left both)
        _preview.Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
            {
                HideLauncherIfFocusLeftBoth();
            }
        };
        ViewModel.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SearchViewModel.SelectedResult))
            {
                DispatcherQueue.TryEnqueue(ScheduleFollowSelection);
            }
        };
        return _preview;
    }

    /// <summary>Follow selection: arrowing through results retargets the preview, debounced so only the last one loads.</summary>
    private void ScheduleFollowSelection()
    {
        if (_preview is not { IsShown: true, FollowSelection: true } || ViewModel.SelectedResult is null)
        {
            return;
        }

        if (_followTimer is null)
        {
            _followTimer = DispatcherQueue.CreateTimer();
            _followTimer.Interval = TimeSpan.FromMilliseconds(150);
            _followTimer.IsRepeating = false;
            _followTimer.Tick += (t, _) =>
            {
                t.Stop();
                if (_preview is { IsShown: true, FollowSelection: true } && ViewModel.SelectedResult is { } selected)
                {
                    _preview.ShowFor(selected, activate: false);
                }
            };
        }
        _followTimer.Stop();
        _followTimer.Start();
    }

    /// <summary>
    /// Deactivation hides the launcher only when focus went somewhere other than the preview
    /// window. Checked after a short delay: the new foreground window isn't known yet while
    /// the Deactivated event runs.
    /// </summary>
    private void HideLauncherIfFocusLeftBoth()
    {
        if (!_isLauncherVisible || _settingsService.Current.UseNativeWindowChrome || _settingsService.Current.KeepPanelOpen || _isPickingFolder)
        {
            return;
        }
        if (_preview is not { IsShown: true })
        {
            HideLauncher();
            return;
        }

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(50);
        timer.IsRepeating = false;
        timer.Tick += (t, _) =>
        {
            t.Stop();
            var foreground = GetForegroundWindow();
            // An invisible window taking the foreground is not the user going elsewhere: Excel's
            // preview server activates its hidden main window while loading (the preview gives it back).
            if (_isLauncherVisible && foreground != _hwnd && foreground != _preview?.Hwnd && IsWindowVisible(foreground))
            {
                HideLauncher();
            }
        };
        timer.Start();
    }

    // ---- Sort + date-modified refine bar ----

    private void SortMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioMenuFlyoutItem { Tag: string tag } item && Enum.TryParse<SearchSortOrder>(tag, out var sort))
        {
            ViewModel.SelectedSortOrder = sort;
            SortDropDownText.Text = item.Text;
        }
        SearchInputBox.Focus(FocusState.Programmatic);
    }

    private void ModifiedMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is RadioMenuFlyoutItem { Tag: string tag } item && Enum.TryParse<ModifiedWithin>(tag, out var within))
        {
            ViewModel.SelectedModifiedWithin = within;
            ModifiedDropDownText.Text = item.Text;
        }
        SearchInputBox.Focus(FocusState.Programmatic);
    }

    // ---- Drag results out (Outlook attachment, Teams, Explorer copy) ----

    private void ResultItems_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (e.Items.FirstOrDefault() is not SearchResult result)
        {
            e.Cancel = true;
            return;
        }

        e.Data.RequestedOperation = DataPackageOperation.Copy; // never move company files by accident
        e.Data.Properties.Title = result.Name;
        e.Data.SetText(result.FullPath);
        // Resolved only when a drop target asks — keeps drag start instant on UNC paths
        e.Data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            try
            {
                IStorageItem item = result.IsDirectory
                    ? await StorageFolder.GetFolderFromPathAsync(result.FullPath)
                    : await StorageFile.GetFileFromPathAsync(result.FullPath);
                request.SetData(new List<IStorageItem> { item });
            }
            catch (Exception ex)
            {
                App.Log.Write(Microsoft.Extensions.Logging.LogLevel.Warning, "Drag", $"Could not provide {result.FullPath}", ex);
            }
            finally
            {
                deferral.Complete();
            }
        });
    }

    // ---- Update notice (background check of the IT update folder) ----

    private AvailableUpdate? _availableUpdate;

    /// <summary>
    /// Banner in the launcher + tray marker; a Windows notification only once per version and
    /// only from the background check (a manual "Check for updates" is already on screen).
    /// </summary>
    public void ShowUpdateAvailable(AvailableUpdate update, bool fromBackgroundCheck = false)
    {
        _availableUpdate = update;
        var version = update.Version.ToString();
        UpdateInfoBar.Severity = InfoBarSeverity.Informational;
        UpdateInfoBar.Message = Loc.F("Searchlight {0} is ready to install.", version);
        UpdateInfoBar.IsOpen = true;

        var notify = fromBackgroundCheck && _settingsService.Current.NotifiedUpdateVersion != version;
        var title = Loc.T("Update available");
        var message = Loc.F("Searchlight {0} is ready to install. Click to update.", version);
        // Prefer a real toast (kept in Win+N, survives Do Not Disturb); tray balloon only as fallback
        var toastShown = notify && ToastNotifier.TryShow(title, message, tag: "update-" + version);
        var trayAccepted = _systemTrayService.ShowUpdateAvailable(version, title, message, notify && !toastShown);
        var channel = !notify ? "not needed" : toastShown ? "toast" : trayAccepted ? "tray balloon (fallback)" : "FAILED";
        App.Log.Write(
            notify && !toastShown && !trayAccepted ? Microsoft.Extensions.Logging.LogLevel.Warning : Microsoft.Extensions.Logging.LogLevel.Information,
            "Update",
            $"Tray marked for {version}; Windows notification: {channel}");
        if (notify && (toastShown || trayAccepted))
        {
            _settingsService.Current.NotifiedUpdateVersion = version;
            _settingsService.Save();
        }
    }

    private void UpdateInstallButton_Click(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is null)
        {
            return;
        }
        try
        {
            // Copy locally first: running setup from the share would lock it for other users
            // and fail mid-install if the connection drops.
            var local = Path.Combine(Path.GetTempPath(), Path.GetFileName(_availableUpdate.InstallerPath));
            File.Copy(_availableUpdate.InstallerPath, local, overwrite: true);

            // Run only an installer signed with the publisher's own certificate, checked on the local
            // copy (the one that runs): anyone who can write to the update share could drop a file there
            var signature = InstallerSignature.Check(local);
            if (signature != InstallerSignature.Result.Trusted)
            {
                try { File.Delete(local); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                App.Log.Write(Microsoft.Extensions.Logging.LogLevel.Warning, "Update",
                    $"Refused installer {_availableUpdate.InstallerPath}: signature {signature}");
                UpdateInfoBar.Severity = InfoBarSeverity.Error;
                UpdateInfoBar.Message = Loc.T("This update is not signed by the publisher of Searchlight, so it was not installed. Ask IT to check the update folder.");
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(local) { UseShellExecute = true });
            App.Log.Write(Microsoft.Extensions.Logging.LogLevel.Information, "Update", $"Launching installer {local}");
            Application.Current.Exit(); // release our files so setup can replace them
        }
        catch (Exception ex)
        {
            App.Log.Write(Microsoft.Extensions.Logging.LogLevel.Warning, "Update", "Could not start installer", ex);
            UpdateInfoBar.Severity = InfoBarSeverity.Warning;
            UpdateInfoBar.Message = Loc.F("Could not start the installer: {0}", ex.Message);
        }
    }

    private void LanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isApplyingSettings || LanguageComboBox.SelectedItem is not ComboBoxItem { Tag: string language })
        {
            return;
        }
        _settingsService.Current.Language = language;
        _settingsService.Save(); // applied at next start (static text is translated once at startup)
    }

    private void UpdateFolderBox_LostFocus(object sender, RoutedEventArgs e)
    {
        var folder = UpdateFolderBox.Text.Trim();
        _settingsService.Current.UpdateFolder = folder.Length == 0 ? null : folder;
        _settingsService.Save();
    }

    private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        UpdateFolderBox_LostFocus(sender, e);
        var folder = _settingsService.Current.UpdateFolder;
        if (string.IsNullOrWhiteSpace(folder))
        {
            UpdateCheckResultText.Text = Loc.T("Set an update folder first.");
            return;
        }
        UpdateCheckResultText.Text = Loc.T("Checking…");
        var current = typeof(App).Assembly.GetName().Version ?? new Version(0, 0);
        var update = await Task.Run(() => UpdateChecker.FindNewer(folder, current)); // explicit user action: network OK
        if (update is null)
        {
            UpdateCheckResultText.Text = Loc.T(Directory.Exists(folder) ? "You have the latest version." : "Update folder not reachable.");
            return;
        }
        UpdateCheckResultText.Text = Loc.F("Version {0} is available.", update.Version);
        ShowUpdateAvailable(update);
    }

    private void OpenLogFolderButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{App.Log.Directory}\"") { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private void UpdateSkipButton_Click(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is not null)
        {
            _settingsService.Current.SkippedUpdateVersion = _availableUpdate.Version.ToString();
            _settingsService.Save();
        }
        UpdateInfoBar.IsOpen = false;
        _systemTrayService.ClearUpdateAvailable();
    }

    /// <summary>x:Bind helper: inverse bool → Visibility (no converter resources in this app).</summary>
    public Visibility CollapsedWhen(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    // ---- Quick start pickers (empty box): location scope + file types in one slim row ----

    private void BuildQuickLocationChips()
    {
        QuickLocationMenu.Items.Clear();
        foreach (var option in ViewModel.ScopeOptions)
        {
            var item = new RadioMenuFlyoutItem
            {
                Text = option.RootId is null ? Loc.T("All locations") : option.DisplayName,
                GroupName = "QuickLocationGroup",
                Tag = option
            };
            item.Click += QuickLocationChip_Click;
            QuickLocationMenu.Items.Add(item);
            if (option.RootId is null && ViewModel.ScopeOptions.Count > 1)
            {
                QuickLocationMenu.Items.Add(new MenuFlyoutSeparator());
            }
        }
        SyncQuickStartChips();
    }

    private void SyncQuickStartChips()
    {
        var scope = ViewModel.SelectedScope;
        foreach (var item in QuickLocationMenu.Items.OfType<RadioMenuFlyoutItem>())
        {
            item.IsChecked = item.Tag is SearchScopeOption option && option.RootId == scope?.RootId;
        }
        bool scoped = scope?.RootId is not null;
        QuickLocationText.Text = scoped ? scope!.DisplayName : Loc.T("All locations");

        var filter = ViewModel.SelectedFileTypeFilter;
        var picked = new List<string>();
        foreach (var box in QuickTypeChips.Children.OfType<CheckBox>())
        {
            bool on = Enum.TryParse<SearchFileTypeFilter>(box.Tag as string, out var flag) &&
                filter != SearchFileTypeFilter.All && filter.HasFlag(flag);
            box.IsChecked = on;
            if (on && box.Content is StackPanel { Children: [_, TextBlock label] })
            {
                picked.Add(label.Text);
            }
        }
        bool typed = picked.Count > 0;
        QuickTypeText.Text = picked.Count switch
        {
            0 => Loc.T("All types"),
            1 => picked[0],
            _ => Loc.F("{0} types", picked.Count)
        };

        // A picker that narrows the search reads in the accent colour, like a selected chip did
        SetQuickPickerActive(QuickLocationText, QuickLocationIcon, scoped);
        SetQuickPickerActive(QuickTypeText, QuickTypeIcon, typed);
        QuickClearButton.Visibility = scoped || typed ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetQuickPickerActive(TextBlock text, FontIcon icon, bool active)
    {
        if (!active)
        {
            text.ClearValue(TextBlock.ForegroundProperty);
            icon.ClearValue(IconElement.ForegroundProperty);
            return;
        }
        // Same tones as AccentTextFillColorPrimary, resolved for this panel's own theme
        var settings = new Windows.UI.ViewManagement.UISettings();
        var color = settings.GetColorValue(QuickStartPanel.ActualTheme == ElementTheme.Light
            ? Windows.UI.ViewManagement.UIColorType.AccentDark2
            : Windows.UI.ViewManagement.UIColorType.AccentLight3);
        var brush = new SolidColorBrush(color);
        text.Foreground = brush;
        icon.Foreground = brush;
    }

    private void QuickLocationChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SearchScopeOption option })
        {
            ViewModel.SelectedScope = option; // same scope as the "Search in" bar — filters in SQLite, no scan
        }
        SyncQuickStartChips();
        SearchInputBox.Focus(FocusState.Programmatic);
    }

    private void QuickClearButton_Click(object sender, RoutedEventArgs e)
    {
        var all = ViewModel.ScopeOptions.FirstOrDefault(o => o.RootId is null);
        if (all is not null)
        {
            ViewModel.SelectedScope = all;
        }
        ResetFileTypeFilterButton_Click(sender, e);
        SyncQuickStartChips();
        SearchInputBox.Focus(FocusState.Programmatic);
    }

    private void QuickBrowse_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string keyword })
        {
            return;
        }
        var text = keyword + " "; // the space: typing next narrows the view by name
        SearchInputBox.Text = text;
        SearchInputBox.SelectionStart = text.Length;
        SearchInputBox.Focus(FocusState.Programmatic);
    }

    private void QuickTypeChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string tag } ||
            !Enum.TryParse<SearchFileTypeFilter>(tag, out var flag))
        {
            return;
        }

        if (flag == SearchFileTypeFilter.All)
        {
            ResetFileTypeFilterButton_Click(sender, e); // same as the side panel's "All items"
            SyncQuickStartChips();
            return;
        }

        // Mirror into the side-panel checkboxes so both UIs always agree
        CheckBox box = flag switch
        {
            SearchFileTypeFilter.Pdf => FilterPdfCheck,
            SearchFileTypeFilter.CadDrawings => FilterCadCheck,
            SearchFileTypeFilter.ThreeDModels => Filter3DCheck,
            SearchFileTypeFilter.Photos => FilterPhotosCheck,
            SearchFileTypeFilter.Office => FilterOfficeCheck,
            _ => FilterFoldersCheck
        };
        box.IsChecked = !ViewModel.SelectedFileTypeFilter.HasFlag(flag);
        FileTypeFilterCheckBox_Click(box, e);
        SyncQuickStartChips();
    }

    private void RemoveRecentItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string query)
        {
            ViewModel.RemoveRecentSearch(query);
        }
    }

    private void LoadMoreButton_Click(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
        => _ = ViewModel.LoadMoreResultsAsync();

    private void ResultsListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SearchResult clicked)
        {
            ViewModel.SelectedResult = clicked;
        }
    }

    private void ResultsListView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        ViewModel.OpenSelectedResult();
    }

    private void ResultItemGrid_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SearchResult result })
        {
            return;
        }
        // Shared template: a recent-file row selects in its own list, not the results list
        if (ViewModel.IsRecentFileEntry(result))
        {
            ViewModel.SelectedRecentFile = result;
        }
        else
        {
            ViewModel.SelectedResult = result;
        }
    }

    private async void ResultContextMenuFlyout_Opening(object sender, object e)
    {
        UiTranslator.TranslateFlyout(sender as FlyoutBase);
        if (sender is not MenuFlyout flyout ||
            flyout.Items.FirstOrDefault() is not MenuFlyoutItem { Tag: SearchResult result } openItem)
        {
            return;
        }

        UpdateFavoriteMenuItem(flyout, result);

        // "Remove from recent" only applies to rows of the Recently opened list
        var recentVisibility = ViewModel.IsRecentFileEntry(result) ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in flyout.Items)
        {
            if (item.Name is "RemoveFromRecentMenuItem" or "RemoveFromRecentSeparator")
            {
                item.Visibility = recentVisibility;
            }
        }

        var appIconSource = await ShellThumbnailService.TryLoadAssociatedAppIconAsync(
            result.FullPath,
            result.Extension,
            result.IsDirectory,
            pixelSize: 20);

        if (appIconSource is not null)
        {
            openItem.Icon = new ImageIcon
            {
                Source = appIconSource
            };
        }
    }

    private void ContextMenuOpen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: SearchResult result })
        {
            ViewModel.OpenResultItem(result);
        }
    }

    private void ContextMenuOpenInFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: SearchResult result })
        {
            ViewModel.RevealResultItemInExplorer(result);
        }
    }

    private async void ContextMenuCopyFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: SearchResult result })
        {
            await CopyItemOrPathToClipboardAsync(result);
        }
    }

    private void ContextMenuCopyPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: SearchResult result })
        {
            CopyPathToClipboard(result);
        }
    }

    private void ContextMenuProperties_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: SearchResult result })
        {
            ViewModel.ShowResultItemProperties(result);
        }
    }

    private void CopyPathToClipboard(SearchResult result)
    {
        try
        {
            var package = new DataPackage
            {
                RequestedOperation = DataPackageOperation.Copy
            };
            package.SetText($"\"{result.FullPath}\"");
            Clipboard.SetContent(package);
            Clipboard.Flush();
        }
        catch
        {
            ViewModel.StatusText = Loc.F("Could not copy path: {0}", result.Name);
        }
        ViewModel.StatusText = Loc.F("Copied path: {0}", result.Name);
    }

    private async Task ShowItemNotFoundDialogAsync(SearchResult result)
    {
        var root = RootManagement.Roots.FirstOrDefault(r => r.Id == result.RootId);
        var dialog = new ContentDialog
        {
            Title = Loc.T("Item not found"),
            Content = $"'{result.Name}' was moved, renamed, or deleted on the server.\n\nIt has been removed from your results and its folder re-checked. If it was moved to another folder, a full sync of the location will find it.",
            CloseButtonText = "OK",
            SecondaryButtonText = root is not null ? Loc.F("Sync '{0}'", root.Name) : null,
            DefaultButton = root is not null ? ContentDialogButton.Secondary : ContentDialogButton.None,
            XamlRoot = Content.XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Secondary && root is not null)
        {
            await RootManagement.SynchronizeRootAsync(root);
        }
    }

    private async Task CopyItemOrPathToClipboardAsync(SearchResult result)
    {
        if (result.IsDirectory ? !Directory.Exists(result.FullPath) : !File.Exists(result.FullPath))
        {
            ViewModel.HandleMissingResult(result);
            return;
        }

        try
        {
            var package = new DataPackage
            {
                RequestedOperation = DataPackageOperation.Copy
            };
            package.SetText(result.FullPath);

            if (!result.IsDirectory && File.Exists(result.FullPath))
            {
                var file = await StorageFile.GetFileFromPathAsync(result.FullPath);
                package.SetStorageItems([file]);
            }
            else if (result.IsDirectory && Directory.Exists(result.FullPath))
            {
                var folder = await StorageFolder.GetFolderFromPathAsync(result.FullPath);
                package.SetStorageItems([folder]);
            }

            Clipboard.SetContent(package);
            Clipboard.Flush();
            ViewModel.StatusText = Loc.F("Copied '{0}' to clipboard", result.Name);
        }
        catch
        {
            CopyPathToClipboard(result);
        }
    }

    private async void ResultsListView_ContainerContentChanging(
        ListViewBase sender,
        ContainerContentChangingEventArgs args)
    {
        var container = args.ItemContainer;
        if (container?.ContentTemplateRoot is not Grid rootGrid)
        {
            return;
        }

        var fallbackBorder = rootGrid.FindName("FallbackIconBorder") as Border;
        var thumbnailBorder = rootGrid.FindName("ThumbnailBorder") as Border;
        var thumbnailImage = rootGrid.FindName("ShellThumbnailImage") as Image;

        if (fallbackBorder is null || thumbnailBorder is null || thumbnailImage is null)
        {
            return;
        }

        if (args.InRecycleQueue || args.Item is not SearchResult result)
        {
            if (rootGrid.FindName("RowHoverActions") is UIElement hover)
            {
                hover.Opacity = 0;
                hover.IsHitTestVisible = false;
            }
            container.Tag = null;
            thumbnailImage.Source = null;
            thumbnailBorder.Visibility = Visibility.Collapsed;
            fallbackBorder.Visibility = Visibility.Visible;
            return;
        }

        var targetPath = result.FullPath;
        container.Tag = targetPath;
        DecorateRow(rootGrid, result);

        // Fast path: a row whose extension was already resolved renders its icon
        // synchronously in this same layout pass — no glyph→icon flicker, no await.
        var cached = ShellThumbnailService.TryGetCachedIcon(targetPath, result.Extension, result.IsDirectory, 48);
        if (cached is not null)
        {
            thumbnailImage.Source = cached;
            thumbnailBorder.Visibility = Visibility.Visible;
            fallbackBorder.Visibility = Visibility.Collapsed;
            return;
        }

        thumbnailImage.Source = null;
        thumbnailBorder.Visibility = Visibility.Collapsed;
        fallbackBorder.Visibility = Visibility.Visible;

        var thumb = await ShellThumbnailService.ResolveIconAsync(
            targetPath, result.Extension, result.IsDirectory, pixelSize: 48);

        if (thumb is not null &&
            string.Equals(container.Tag as string, targetPath, StringComparison.OrdinalIgnoreCase))
        {
            thumbnailImage.Source = thumb;
            thumbnailBorder.Visibility = Visibility.Visible;
            fallbackBorder.Visibility = Visibility.Collapsed;
        }
    }

    private async void RootsListView_ContainerContentChanging(
        ListViewBase sender,
        ContainerContentChangingEventArgs args)
    {
        var container = args.ItemContainer;
        if (container?.ContentTemplateRoot is not FrameworkElement templateRoot)
        {
            return;
        }
        UiTranslator.TranslateTemplate(templateRoot); // "Sync", tooltips, "More actions" menu

        var fallbackBorder = templateRoot.FindName("RootFallbackIconBorder") as Border;
        var thumbnailBorder = templateRoot.FindName("RootThumbnailBorder") as Border;
        var thumbnailImage = templateRoot.FindName("RootShellThumbnailImage") as Image;

        if (fallbackBorder is null || thumbnailBorder is null || thumbnailImage is null)
        {
            return;
        }

        if (args.InRecycleQueue || args.Item is not SearchRoot root)
        {
            container.Tag = null;
            thumbnailImage.Source = null;
            thumbnailBorder.Visibility = Visibility.Collapsed;
            fallbackBorder.Visibility = Visibility.Visible;
            return;
        }

        var targetPath = root.Path;
        container.Tag = targetPath;
        thumbnailImage.Source = null;
        thumbnailBorder.Visibility = Visibility.Collapsed;
        fallbackBorder.Visibility = Visibility.Visible;

        var thumb = await ShellThumbnailService.TryLoadLocationFolderIconAsync(targetPath, pixelSize: 48);
        if (thumb is not null &&
            string.Equals(container.Tag as string, targetPath, StringComparison.OrdinalIgnoreCase))
        {
            thumbnailImage.Source = thumb;
            thumbnailBorder.Visibility = Visibility.Visible;
            fallbackBorder.Visibility = Visibility.Collapsed;
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _systemTrayService.Dispose();
        _hotkeyService.Dispose();
        _singleInstanceService.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern long GetWindowLongPtr(nint hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern long SetWindowLongPtr(nint hWnd, int nIndex, long dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter,
        int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")]
    private static extern nint SetClassLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("gdi32.dll")]
    private static extern nint CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(nint hWnd, nint hRgn, bool bRedraw);

    [DllImport("gdi32.dll")]
    private static extern nint CreateSolidBrush(uint crColor);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }
}

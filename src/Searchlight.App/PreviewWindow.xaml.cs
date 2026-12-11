using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Searchlight.App.Services;
using Searchlight.Core.Localization;
using Searchlight.Core.Models;
using Searchlight.Core.Preview;
using Searchlight.Core.Services;
using Searchlight.Core.ViewModels;
using Microsoft.Extensions.Logging;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace Searchlight.App;

/// <summary>
/// Movable, resizable preview window (native title bar with minimize / maximize / close).
/// One instance, created on first preview and reused; closing only hides it. Rich previews
/// run in a WebView2 hosting the bundled offline viewer (Viewer\ → https://viewer.searchlight);
/// everything else shows the shell thumbnail.
/// </summary>
public sealed partial class PreviewWindow : Window
{
    private static readonly string[] ViewerStringKeys = ["Fit", "Wireframe", "Grid", "Layers", "Showing the first 2 MB", "Showing the first 5,000 rows"];
    private const string ViewerIndexUrl = PreviewFileServer.ViewerOrigin + "/index.html";

    private readonly SearchViewModel _viewModel;
    private readonly IUserSettingsService _settings;
    private readonly PreviewSession _session = new();
    private readonly PreviewFileServer _server;
    private readonly AppWindow _appWindow;
    private readonly nint _hwnd;

    private SearchResult? _current;
    private PreviewKind _kind;
    private CancellationTokenSource? _loadCts;
    private int _requestId;
    private string? _serveToken;
    private string? _servePath;

    private Task<bool>? _webInit;
    private bool _webUnavailable;
    private bool _pageOnViewer;
    private bool _warmed;
    private TaskCompletionSource? _pageReady;
    private ulong? _viewerNavigationId;
    private PreviewPerf? _perf;
    private readonly PreviewHandlerHost _handlerHost;

    private bool _allowClose;
    private bool _placedOnce;

    public PreviewWindow(SearchViewModel viewModel, IUserSettingsService settings)
    {
        _viewModel = viewModel;
        _settings = settings;
        InitializeComponent();
        UiTranslator.Translate(RootGrid);
        _ = Task.Run(PreviewStager.Trim); // abandoned partial copies, cap after an upgrade

        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _appWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(_hwnd));
        _server = new PreviewFileServer(ResolveToken, _session.IsTokenCurrent);
        _handlerHost = new PreviewHandlerHost(_hwnd, DispatcherQueue);

        Title = "Searchlight";
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = true;
            presenter.IsMaximizable = true;
            presenter.IsMinimizable = true;
            presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: true);
        }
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

        _appWindow.Closing += (_, args) =>
        {
            if (!_allowClose)
            {
                args.Cancel = true;
                Hide();
            }
        };
        _appWindow.Changed += AppWindow_Changed;

        FollowToggle.IsChecked = _settings.Current.PreviewFollowSelection;
        ApplyTheme(ThemeFromSetting(_settings.Current.Theme));
    }

    /// <summary>Whether the window is on screen (shown and not hidden; minimized still counts).</summary>
    public bool IsShown { get; private set; }

    public bool FollowSelection => FollowToggle.IsChecked == true;

    public nint Hwnd => _hwnd;

    /// <summary>Supplies the launcher's bounds for the first placement (null = center on the primary monitor).</summary>
    public Func<PixelRect?>? LauncherBounds { get; set; }

    public event EventHandler? Hidden;

    public event EventHandler<bool>? FollowSelectionChanged;

    /// <summary>Shows (or retargets) the preview. activate=false keeps keyboard focus in the launcher.</summary>
    public void ShowFor(SearchResult result, bool activate)
    {
        if (!IsShown)
        {
            PlaceWindow();
            _appWindow.Show(activate);
            IsShown = true;
        }
        else if (activate)
        {
            if (_appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p)
            {
                p.Restore();
            }
            Activate();
        }

        if (_current is not null && _current.FullPath == result.FullPath && _kind != PreviewKind.None && FallbackPanel.Visibility != Visibility.Visible)
        {
            return; // already showing this file
        }
        _ = LoadAsync(result, confirmed: false);
    }

    /// <summary>Hides the window, stops any load and drops the file token.</summary>
    public void Hide()
    {
        if (!IsShown)
        {
            return;
        }
        SaveBounds();
        CancelLoad();
        _session.Revoke();
        _serveToken = null;
        _servePath = null;
        PostToPage("{\"type\":\"unload\"}");
        // Nothing is displayed any more: reopening the same file must load it again
        _current = null;
        _kind = PreviewKind.None;
        LoadingOverlay.Visibility = Visibility.Collapsed;
        _appWindow.Hide();
        IsShown = false;
        Hidden?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>App exit: save bounds and really close.</summary>
    public void Shutdown()
    {
        if (IsShown)
        {
            SaveBounds();
        }
        _handlerHost.CloseAndWait(TimeSpan.FromSeconds(2));
        CancelLoad();
        _allowClose = true;
        Close();
    }

    public void ApplyTheme(ElementTheme theme)
    {
        RootGrid.RequestedTheme = theme;
        ApplyTitlebarTheme();
        PostToPage($"{{\"type\":\"theme\",\"theme\":\"{PageTheme()}\"}}");
    }

    public static ElementTheme ThemeFromSetting(string? theme) => theme switch
    {
        "Light" => ElementTheme.Light,
        "Dark" => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };

    // ---- Loading ----

    private async Task LoadAsync(SearchResult result, bool confirmed)
    {
        try
        {
            await LoadCoreAsync(result, confirmed);
        }
        catch (Exception ex)
        {
            // Fire-and-forget caller: never leave the spinner up (e.g. WebView2 died mid-load)
            App.Log.Write(LogLevel.Warning, "Preview", $"Preview of {result.FullPath} failed", ex);
            if (ReferenceEquals(_current, result) && IsShown)
            {
                ShowFallback(result, Loc.T("Couldn't load the preview"), retry: true);
            }
        }
    }

    private async Task LoadCoreAsync(SearchResult result, bool confirmed)
    {
        CancelLoad();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;
        var myLoad = ++_requestId;

        _current = result;
        _kind = PreviewPolicy.KindFor(result.Extension, result.IsDirectory);
        UpdateHeader(result);
        ConfirmPanel.Visibility = Visibility.Collapsed;

        if (_kind == PreviewKind.None && !result.IsDirectory && SolidWorksPreviewExtractor.IsSolidWorksFile(result.Extension))
        {
            RevokeFile();
            await ShowSolidWorksPreviewAsync(result, myLoad, ct);
            return;
        }

        // Word, Excel, Outlook… and any other type with an out-of-process Windows preview handler
        Guid? handler = null;
        if (_kind is PreviewKind.Office or PreviewKind.None && !result.IsDirectory)
        {
            handler = PreviewHandlerHost.FindHandler(result.Extension);
            if (handler is not null)
            {
                _kind = PreviewKind.Office;
            }
        }

        if (_kind == PreviewKind.Office && handler is null && PreviewPolicy.OfficeWebFallback(result.Extension) is null)
        {
            _kind = PreviewKind.None; // nothing offline can render it (e.g. .msg without Outlook)
        }

        if (_kind == PreviewKind.None)
        {
            RevokeFile();
            var why = result.IsDirectory ? null
                : PreviewPolicy.IsParasolid(result.Extension) ? Loc.T("3D preview of Parasolid (.x_t) files isn't supported – open in CAD")
                : Loc.T("No preview for this file type");
            ShowFallback(result, why, retry: false); // with the shell thumbnail when Windows has one
            return;
        }

        if (!confirmed && PreviewPolicy.NeedsLoadConfirmation(_kind, result.Extension, result.Size))
        {
            RevokeFile();
            Web.Visibility = Visibility.Collapsed;
            FallbackPanel.Visibility = Visibility.Collapsed;
            LoadingOverlay.Visibility = Visibility.Collapsed;
            var size = FormatSize(result.Size ?? 0);
            ConfirmTitle.Text = _kind == PreviewKind.Model3D
                ? Loc.F("Large 3D model ({0})", size)
                : Loc.F("Large drawing ({0})", size);
            ConfirmText.Text = _kind == PreviewKind.Model3D
                ? Loc.T("The preview builds the whole model in memory. A file this big can use several GB of RAM and most of the CPU, take a minute or more, and the preview may stop responding until it is done. Opening it in your CAD program is usually faster.")
                : Loc.T("The preview reads and draws the whole drawing. A file this big can use a lot of memory and CPU and take a long time, and the preview may stop responding until it is done. Opening it in your CAD program is usually faster.");
            ConfirmPanel.Visibility = Visibility.Visible;
            return;
        }

        ShowLoading(result.Size);
        _ = ShowPlaceholderAsync(result, myLoad, ct);
        var perf = new PreviewPerf(result, _kind);
        _perf = perf;

        // WebView start-up and reading the file overlap: neither waits for the other.
        var webTask = EnsureWebAsync();
        var request = _session.Begin(result.FullPath, _kind);
        _serveToken = null;
        string servePath;
        try
        {
            if (_kind is PreviewKind.Video or PreviewKind.Audio)
            {
                servePath = result.FullPath; // streamed with byte ranges; copying a whole video first would be slow
            }
            else
            {
                var size = result.Size;
                var progress = new Progress<long>(bytes =>
                {
                    if (myLoad == _requestId && size is > 0)
                    {
                        var pct = Math.Min(100, bytes * 100.0 / size.Value);
                        LoadingProgress.IsIndeterminate = false;
                        LoadingProgress.Value = pct;
                        LoadingText.Text = Loc.F("Reading the file… {0} % ({1} of {2})", (int)pct, FormatBytes(bytes), FormatBytes(size.Value));
                    }
                });
                servePath = await Task.Run(() => PreviewStager.StageAsync(result.FullPath, _kind, progress, ct), ct);
            }
            perf.Mark("file ready");
            if (myLoad == _requestId)
            {
                LoadingText.Text = Loc.T("Opening the preview…");
                LoadingProgress.IsIndeterminate = true;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (myLoad != _requestId)
            {
                return;
            }
            App.Log.Write(LogLevel.Information, "Preview", $"Couldn't read {result.FullPath}: {ex.Message}");
            ShowFallback(result, Loc.T("Couldn't reach the file"), retry: true);
            return;
        }

        if (handler is { } clsid)
        {
            if (await _handlerHost.ShowAsync(clsid, servePath, ContentBounds(), ct))
            {
                // Still the current load: any newer one closes the handler first.
                Web.Visibility = Visibility.Collapsed;
                LoadingOverlay.Visibility = Visibility.Collapsed;
                FallbackPanel.Visibility = Visibility.Collapsed;
                _handlerHost.SetBounds(ContentBounds()); // the first layout may have finished meanwhile
                perf.Mark("preview handler");
                perf.Finish("shown");
                return;
            }
            if (ct.IsCancellationRequested || myLoad != _requestId)
            {
                return;
            }
            if (PreviewPolicy.OfficeWebFallback(result.Extension) is null)
            {
                perf.Mark("preview handler failed");
                perf.Finish("error");
                ShowFallback(result, Loc.T("Couldn't load the preview"), retry: true);
                return;
            }
            perf.Mark("preview handler failed");
        }

        if (!await webTask || ct.IsCancellationRequested)
        {
            if (!ct.IsCancellationRequested && myLoad == _requestId)
            {
                ShowFallback(result, Loc.T("Preview needs the Microsoft Edge WebView2 Runtime, which is not installed."), retry: false);
            }
            return;
        }
        perf.Mark("webview ready");

        if (myLoad != _requestId || !_session.IsCurrent(request.RequestId) || ct.IsCancellationRequested)
        {
            return;
        }

        _servePath = servePath;
        _serveToken = request.Token;

        if (!await EnsureViewerPageAsync(ct) || myLoad != _requestId)
        {
            return;
        }
        perf.Mark("page ready");

        var strings = ViewerStringKeys.ToDictionary(k => k, Loc.T);
        var message = new PreviewLoadMessage("load", request.RequestId, PreviewMessages.KindName(_kind), request.FileUrl,
            result.Name, Path.GetExtension(servePath), result.Size, PageTheme(), strings);
        perf.RequestId = request.RequestId;
        Web.CoreWebView2.PostWebMessageAsJson(PreviewMessages.ToJson(message));
    }

    private string? ResolveToken(string token) =>
        token == _serveToken && _session.TryResolve(token, out _) ? _servePath : null;

    private void RevokeFile()
    {
        _session.Revoke();
        _serveToken = null;
        _servePath = null;
        PostToPage("{\"type\":\"unload\"}");
    }

    private void CancelLoad()
    {
        _handlerHost.Close();
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        _requestId++;
    }

    private Task<bool> EnsureWebAsync()
    {
        if (_webUnavailable)
        {
            return Task.FromResult(false);
        }
        return _webInit ??= InitializeWebAsync();
    }

    private async Task<bool> InitializeWebAsync()
    {
        try
        {
            Web.Visibility = Visibility.Visible;
            var userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                LocalDatabaseConfig.ApplicationFolderName, "WebView2");
            var env = await CoreWebView2Environment.CreateWithOptionsAsync(string.Empty, userData, new CoreWebView2EnvironmentOptions());
            await Web.EnsureCoreWebView2Async(env);
            var core = Web.CoreWebView2;

            core.SetVirtualHostNameToFolderMapping(PreviewFileServer.ViewerHost,
                Path.Combine(AppContext.BaseDirectory, "Viewer"), CoreWebView2HostResourceAccessKind.DenyCors);
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) => _server.Handle(core, e);
            core.NavigationStarting += (_, e) =>
            {
                if (!PreviewFileServer.IsAllowedNavigation(e.Uri))
                {
                    e.Cancel = true;
                    return;
                }
                if (e.Uri.StartsWith(ViewerIndexUrl, StringComparison.OrdinalIgnoreCase))
                {
                    _viewerNavigationId = e.NavigationId;
                }
            };
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.NavigationCompleted += Core_NavigationCompleted;
            core.WebMessageReceived += Core_WebMessageReceived;
            core.ProcessFailed += (_, e) =>
            {
                App.Log.Write(LogLevel.Warning, "Preview", $"WebView2 process failed: {e.ProcessFailedKind}");
                _pageOnViewer = false;
                if (_current is not null && IsShown)
                {
                    ShowFallback(_current, Loc.T("Couldn't load the preview"), retry: true);
                }
            };

            var settings = core.Settings;
            settings.AreDefaultContextMenusEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsGeneralAutofillEnabled = false;
            settings.IsPasswordAutosaveEnabled = false;
#if !DEBUG
            settings.AreDevToolsEnabled = false;
#endif
            Web.DefaultBackgroundColor = Colors.Transparent;
            return true;
        }
        catch (Exception ex)
        {
            _webUnavailable = true;
            Web.Visibility = Visibility.Collapsed;
            App.Log.Write(LogLevel.Warning, "Preview", "WebView2 unavailable; preview falls back to thumbnails", ex);
            return false;
        }
    }

    private async Task<bool> EnsureViewerPageAsync(CancellationToken ct)
    {
        if (_pageOnViewer && _pageReady?.Task.IsCompletedSuccessfully == true)
        {
            return true;
        }
        if (!_pageOnViewer || _pageReady is null)
        {
            _pageReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pageOnViewer = true;
            _warmed = false; // a new page has nothing loaded yet
            Web.CoreWebView2.Navigate(ViewerIndexUrl);
        }
        try
        {
            await _pageReady.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            if (!_warmed)
            {
                // Load the DWG and STEP readers in the background (after the current file), so the
                // first drawing or model doesn't pay their start-up.
                _warmed = true;
                Web.CoreWebView2.PostWebMessageAsJson("{\"type\":\"warm\",\"kinds\":[\"cad2d\",\"model3d\"]}");
            }
            return true;
        }
        catch (TimeoutException)
        {
            _pageOnViewer = false;
            App.Log.Write(LogLevel.Warning, "Preview", "Viewer page did not start");
            if (_current is not null)
            {
                ShowFallback(_current, Loc.T("Couldn't load the preview"), retry: true);
            }
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private void Core_NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (args.NavigationId == _viewerNavigationId && !args.IsSuccess && _pageOnViewer)
        {
            _pageOnViewer = false;
            _warmed = false;
        }
    }

    private void Core_WebMessageReceived(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!Uri.TryCreate(args.Source, UriKind.Absolute, out var source) || source.Host != PreviewFileServer.ViewerHost)
        {
            return;
        }
        var ev = PreviewMessages.Parse(args.WebMessageAsJson);
        if (ev is null)
        {
            return;
        }

        switch (ev.Type)
        {
            case "ready":
                _pageReady?.TrySetResult();
                break;
            case "key" when ev.Message == "Escape":
                Hide();
                break;
            case "key" when ev.Message == "F11":
                ToggleMaximize();
                break;
            case "perf" when _perf is { } perf && perf.RequestId == ev.RequestId:
                perf.MarkViewer(ev.Message ?? "?", ev.Ms ?? 0);
                break;
            case "progress" when _session.IsCurrent(ev.RequestId) && ev.Percent is { } pct:
                LoadingProgress.IsIndeterminate = false;
                LoadingProgress.Value = pct;
                break;
            case "loaded" when _session.IsCurrent(ev.RequestId):
                ShowWeb();
                _perf?.Finish("shown");
                break;
            case "error" when _session.IsCurrent(ev.RequestId) && _current is not null:
                _perf?.Finish("error");
                App.Log.Write(LogLevel.Information, "Preview", $"Viewer could not show {_current.FullPath}: {ev.Message}");
                ShowFallback(_current, Loc.T(ev.Message == "timeout" ? "Couldn't reach the file" : "Couldn't load the preview"), retry: true);
                break;
        }
    }

    // ---- Panels ----

    private void ShowLoading(long? size)
    {
        ConfirmPanel.Visibility = Visibility.Collapsed;
        FallbackPanel.Visibility = Visibility.Collapsed;
        LoadingProgress.IsIndeterminate = size is not > 0;
        LoadingProgress.Value = 0;
        LoadingText.Text = Loc.T("Loading preview…");
        SetPlaceholder(null);
        LoadingOverlay.Visibility = Visibility.Visible;
    }

    /// <summary>With a picture the status moves under it; without one it is centred.</summary>
    private void SetPlaceholder(ImageSource? picture)
    {
        LoadingPlaceholder.Source = picture;
        // Saved previews are small (a DWG's is ~180 px): enlarge a little, never into a blur.
        var (w, h) = picture is BitmapImage { PixelWidth: > 0 } b ? (b.PixelWidth * 2.5, b.PixelHeight * 2.5) : (double.PositiveInfinity, double.PositiveInfinity);
        LoadingPlaceholder.MaxWidth = w;
        LoadingPlaceholder.MaxHeight = h;
        LoadingPlaceholder.Visibility = picture is null ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetRow(LoadingStatus, picture is null ? 0 : 1);
        Grid.SetRowSpan(LoadingStatus, picture is null ? 2 : 1);
        LoadingRing.Visibility = picture is null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Something to look at while the file loads: the picture saved in a DWG (reads a few KB) or,
    /// for other files, the shell's real thumbnail (never a plain type icon). Best effort, bounded.
    /// </summary>
    private async Task ShowPlaceholderAsync(SearchResult result, int myLoad, CancellationToken ct)
    {
        try
        {
            ImageSource? picture = null;
            if (DwgThumbnailExtractor.IsDwg(result.Extension))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var bytes = await DwgThumbnailExtractor.ExtractAsync(result.FullPath, timeout.Token);
                if (bytes is not null)
                {
                    picture = await DecodeAsync(bytes);
                }
            }
            else if (_kind is PreviewKind.Model3D or PreviewKind.Cad2D or PreviewKind.Pdf or PreviewKind.Office)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                var file = await StorageFile.GetFileFromPathAsync(result.FullPath).AsTask(cts.Token);
                using var thumb = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, 512, ThumbnailOptions.ReturnOnlyIfCached).AsTask(cts.Token);
                if (thumb is { Type: ThumbnailType.Image })
                {
                    var bmp = new BitmapImage();
                    await bmp.SetSourceAsync(thumb).AsTask(cts.Token);
                    picture = bmp;
                }
            }

            if (picture is not null && myLoad == _requestId && LoadingOverlay.Visibility == Visibility.Visible)
            {
                SetPlaceholder(picture);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Only a nicety: the real preview follows.
        }
    }

    private static async Task<ImageSource> DecodeAsync(byte[] bytes)
    {
        var bmp = new BitmapImage();
        using var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await ras.WriteAsync(bytes.AsBuffer());
        ras.Seek(0);
        await bmp.SetSourceAsync(ras);
        return bmp;
    }

    /// <summary>The preview area in physical pixels, client coordinates of the window (for the handler's child window).</summary>
    private RectInt32 ContentBounds()
    {
        var scale = ContentArea.XamlRoot?.RasterizationScale ?? 1.0;
        var origin = ContentArea.ActualOffset; // RootGrid fills the client area; this is its second row
        return new RectInt32(
            (int)Math.Round(origin.X * scale), (int)Math.Round(origin.Y * scale),
            (int)Math.Round(ContentArea.ActualWidth * scale), (int)Math.Round(ContentArea.ActualHeight * scale));
    }

    private void ContentArea_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_handlerHost.IsShowing)
        {
            _handlerHost.SetBounds(ContentBounds());
        }
    }

    private void ShowWeb()
    {
        _handlerHost.Close();
        ConfirmPanel.Visibility = Visibility.Collapsed;
        FallbackPanel.Visibility = Visibility.Collapsed;
        LoadingOverlay.Visibility = Visibility.Collapsed;
        Web.Visibility = Visibility.Visible;
    }

    private void ShowFallback(SearchResult result, string? message, bool retry)
    {
        CancelLoadKeepRequest();
        _handlerHost.Close();
        Web.Visibility = Visibility.Collapsed;
        LoadingOverlay.Visibility = Visibility.Collapsed;
        ConfirmPanel.Visibility = Visibility.Collapsed;
        FallbackMessage.Text = message ?? string.Empty;
        FallbackMessage.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        RetryButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        FallbackGlyph.Glyph = result.IconGlyph;
        FallbackGlyph.Visibility = Visibility.Visible;
        FallbackImage.Source = null;
        _fallbackImageCap = 768;
        FallbackScroll.ChangeView(0, 0, 1, disableAnimation: true);
        FallbackPanel.Visibility = Visibility.Visible;
        FitFallbackImage();
        _ = LoadThumbnailAsync(result);
    }

    /// <summary>
    /// SolidWorks files are a closed format: show the preview picture SolidWorks saved inside the file
    /// (zoomable), or the normal thumbnail fallback when there is none. Off the UI thread, 30 s limit.
    /// </summary>
    private async Task ShowSolidWorksPreviewAsync(SearchResult result, int myLoad, CancellationToken ct)
    {
        ShowLoading(null);
        byte[]? bytes;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            bytes = await SolidWorksPreviewExtractor.ExtractAsync(result.FullPath, timeout.Token);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            if (myLoad != _requestId)
            {
                return;
            }
            App.Log.Write(LogLevel.Information, "Preview", $"Couldn't read SolidWorks preview of {result.FullPath}: {ex.Message}");
            ShowFallback(result, Loc.T("Couldn't reach the file"), retry: true);
            return;
        }

        if (myLoad != _requestId || ct.IsCancellationRequested)
        {
            return;
        }
        if (bytes is null)
        {
            ShowFallback(result, Loc.T("No preview for this file type"), retry: false);
            return;
        }

        try
        {
            var bmp = new BitmapImage();
            using (var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream())
            {
                await ras.WriteAsync(bytes.AsBuffer());
                ras.Seek(0);
                await bmp.SetSourceAsync(ras);
            }
            if (myLoad != _requestId)
            {
                return;
            }
            Web.Visibility = Visibility.Collapsed;
            LoadingOverlay.Visibility = Visibility.Collapsed;
            ConfirmPanel.Visibility = Visibility.Collapsed;
            FallbackMessage.Text = Loc.T("Preview image saved in the file · 3D view needs SolidWorks or eDrawings");
            FallbackMessage.Visibility = Visibility.Visible;
            RetryButton.Visibility = Visibility.Collapsed;
            FallbackGlyph.Visibility = Visibility.Collapsed;
            _fallbackImageCap = double.PositiveInfinity;
            FallbackImage.Source = bmp;
            FallbackScroll.ChangeView(0, 0, 1, disableAnimation: true);
            FallbackPanel.Visibility = Visibility.Visible;
            FitFallbackImage();
        }
        catch (Exception ex)
        {
            App.Log.Write(LogLevel.Information, "Preview", $"SolidWorks preview of {result.FullPath} isn't decodable: {ex.Message}");
            ShowFallback(result, Loc.T("No preview for this file type"), retry: false);
        }
    }

    /// <summary>Largest side of the fallback picture: 768 for shell thumbnails, unlimited for SolidWorks pictures.</summary>
    private double _fallbackImageCap = 768;

    private void FallbackScroll_SizeChanged(object sender, SizeChangedEventArgs e) => FitFallbackImage();

    /// <summary>Fits the picture to the viewport at zoom 1; zooming (Ctrl+wheel, pinch) then pans with the scrollbars.</summary>
    private void FitFallbackImage()
    {
        var w = FallbackScroll.ViewportWidth;
        var h = FallbackScroll.ViewportHeight;
        if (w <= 0 || h <= 0)
        {
            return;
        }
        FallbackImageHost.Width = w;
        FallbackImageHost.Height = h;
        FallbackImage.MaxWidth = Math.Min(_fallbackImageCap, w);
        FallbackImage.MaxHeight = Math.Min(_fallbackImageCap, h);
    }

    private void CancelLoadKeepRequest()
    {
        _loadCts?.Cancel();
    }

    /// <summary>Large shell thumbnail (what Explorer shows), or the decoded image itself. Bounded: 4 s.</summary>
    private async Task LoadThumbnailAsync(SearchResult result)
    {
        const int size = 768;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            ImageSource? source = null;
            if (!result.IsDirectory && PreviewPolicy.KindFor(result.Extension, false) == PreviewKind.Image)
            {
                var bmp = new BitmapImage { DecodePixelWidth = size };
                var file = await StorageFile.GetFileFromPathAsync(result.FullPath).AsTask(cts.Token);
                using var stream = await file.OpenReadAsync().AsTask(cts.Token);
                await bmp.SetSourceAsync(stream).AsTask(cts.Token);
                source = bmp;
            }
            else
            {
                var item = result.IsDirectory
                    ? (IStorageItemProperties)await StorageFolder.GetFolderFromPathAsync(result.FullPath).AsTask(cts.Token)
                    : await StorageFile.GetFileFromPathAsync(result.FullPath).AsTask(cts.Token);
                using var thumb = await item.GetThumbnailAsync(ThumbnailMode.SingleItem, size).AsTask(cts.Token);
                // Parasolid: only a real picture (a CAD add-in's thumbnail), not a blown-up blank type icon
                if (thumb is not null && (thumb.Type == ThumbnailType.Image || !PreviewPolicy.IsParasolid(result.Extension)))
                {
                    var bmp = new BitmapImage();
                    await bmp.SetSourceAsync(thumb).AsTask(cts.Token);
                    source = bmp;
                }
            }

            if (source is not null && ReferenceEquals(_current, result) && double.IsFinite(_fallbackImageCap)) // not over a SolidWorks picture
            {
                FallbackImage.Source = source;
                FallbackGlyph.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception ex)
        {
            App.Log.Write(LogLevel.Information, "Preview", $"No thumbnail for {result.FullPath}: {ex.Message}");
        }
    }

    private void UpdateHeader(SearchResult result)
    {
        HeaderName.Text = result.Name;
        HeaderMeta.Text = string.Join("  ·  ",
            new[] { result.FormattedMetadata, result.RootName, result.ParentPath }.Where(s => !string.IsNullOrWhiteSpace(s)));
        ToolTipService.SetToolTip(HeaderName, result.FullPath);
        Title = $"{result.Name} – Searchlight";
        HeaderGlyph.Glyph = result.IconGlyph;
        HeaderIcon.Source = ShellThumbnailService.TryGetCachedIcon(result.FullPath, result.Extension, result.IsDirectory, 32);
        HeaderGlyph.Visibility = HeaderIcon.Source is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string FormatBytes(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB"
        : bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):0.0} MB"
        : $"{Math.Max(1, bytes / 1024)} KB";

    private static string FormatSize(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0} MB";

    // ---- Header buttons ----

    private void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is not null)
        {
            _viewModel.OpenResultItem(_current);
        }
    }

    private void RevealButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is not null)
        {
            _viewModel.RevealResultItemInExplorer(_current);
        }
    }

    private void CopyPathButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            return;
        }
        try
        {
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(_current.FullPath);
            Clipboard.SetContent(package);
            Clipboard.Flush();
            ToolTipService.SetToolTip(CopyPathButton, Loc.T("Path copied"));
        }
        catch (Exception ex)
        {
            App.Log.Write(LogLevel.Information, "Preview", $"Copy path failed: {ex.Message}");
        }
    }

    private void FollowToggle_Click(object sender, RoutedEventArgs e)
    {
        var on = FollowToggle.IsChecked == true;
        _settings.Current.PreviewFollowSelection = on;
        _settings.Save();
        FollowSelectionChanged?.Invoke(this, on);
    }

#if DEBUG
    /// <summary>Smoke hook: what "Load anyway" does for a large file.</summary>
    internal void SmokeLoadAnyway()
    {
        if (_current is not null && ConfirmPanel.Visibility == Visibility.Visible)
        {
            _ = LoadAsync(_current, confirmed: true);
        }
    }
#endif

    private void LoadAnywayButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is not null)
        {
            _ = LoadAsync(_current, confirmed: true);
        }
    }

    private void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is not null)
        {
            _ = LoadAsync(_current, confirmed: true);
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            return;
        }
        CancelLoad();
        RevokeFile();
        ShowFallback(_current, null, retry: true);
    }

    private void EscapeAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        Hide();
    }

    private void F11Accelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ToggleMaximize();
    }

    private void ToggleMaximize()
    {
        if (_appWindow.Presenter is OverlappedPresenter presenter)
        {
            if (presenter.State == OverlappedPresenterState.Maximized)
            {
                presenter.Restore();
            }
            else
            {
                presenter.Maximize();
            }
        }
    }

    // ---- Window placement and size ----

    private void PlaceWindow()
    {
        try
        {
            // Index, don't enumerate: enumerating FindAll()'s projected list throws E_NOINTERFACE
            // ("No such interface supported") in Windows App SDK 1.6.
            var displays = DisplayArea.FindAll();
            var workAreas = new List<PixelRect>(displays.Count);
            for (var i = 0; i < displays.Count; i++)
            {
                workAreas.Add(ToPixelRect(displays[i].WorkArea));
            }
            PixelRect rect;
            if (_settings.Current.PreviewWindowBounds is { } saved)
            {
                rect = PreviewPlacement.Restore(saved, workAreas);
            }
            else if (_placedOnce)
            {
                return; // keep where the user left it this session
            }
            else
            {
                var launcher = LauncherBounds?.Invoke();
                var display = launcher is { } l
                    ? DisplayArea.GetFromRect(new RectInt32(l.X, l.Y, l.Width, l.Height), DisplayAreaFallback.Nearest)
                    : DisplayArea.Primary;
                var work = ToPixelRect(display.WorkArea);
                var scale = GetDpiForWindow(_hwnd) / 96.0;
                rect = PreviewPlacement.Initial(launcher ?? new PixelRect(work.X + work.Width / 2, work.Y, 0, 0), work,
                    (int)(960 * scale), (int)(720 * scale));
            }
            _appWindow.MoveAndResize(new RectInt32(rect.X, rect.Y, rect.Width, rect.Height));
            _placedOnce = true;
        }
        catch (Exception ex)
        {
            App.Log.Write(LogLevel.Information, "Preview", $"Window placement failed: {ex.Message}");
        }
    }

    private void SaveBounds()
    {
        if (_appWindow.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Restored })
        {
            return; // keep the last normal bounds; maximized/minimized are not a place to restore to
        }
        var p = _appWindow.Position;
        var s = _appWindow.Size;
        _settings.Current.PreviewWindowBounds = new PixelRect(p.X, p.Y, s.Width, s.Height);
        _settings.Save();
    }

    private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (!args.DidSizeChange || _appWindow.Presenter is OverlappedPresenter { State: not OverlappedPresenterState.Restored })
        {
            return;
        }
        var scale = GetDpiForWindow(_hwnd) / 96.0;
        var minW = (int)(PreviewPlacement.MinWidth * scale);
        var minH = (int)(PreviewPlacement.MinHeight * scale);
        var size = _appWindow.Size;
        if (size.Width < minW || size.Height < minH)
        {
            _appWindow.Resize(new SizeInt32(Math.Max(size.Width, minW), Math.Max(size.Height, minH)));
        }
    }

    private static PixelRect ToPixelRect(RectInt32 r) => new(r.X, r.Y, r.Width, r.Height);

    // ---- Theme ----

    private string PageTheme() => RootGrid.ActualTheme == ElementTheme.Light ? "light" : "dark";

    private void RootGrid_ActualThemeChanged(FrameworkElement sender, object args)
    {
        ApplyTitlebarTheme();
        PostToPage($"{{\"type\":\"theme\",\"theme\":\"{PageTheme()}\"}}");
    }

    private void ApplyTitlebarTheme()
    {
        try
        {
            bool dark = RootGrid.ActualTheme != ElementTheme.Light;
            var caption = dark ? Windows.UI.Color.FromArgb(255, 0x20, 0x20, 0x20) : Windows.UI.Color.FromArgb(255, 0xF3, 0xF3, 0xF3);
            var text = dark ? Windows.UI.Color.FromArgb(255, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(255, 0x1B, 0x1B, 0x1B);
            var inactive = dark ? Windows.UI.Color.FromArgb(255, 0x9A, 0x9A, 0x9A) : Windows.UI.Color.FromArgb(255, 0x6B, 0x6B, 0x6B);
            var titleBar = _appWindow.TitleBar;
            titleBar.BackgroundColor = caption;
            titleBar.InactiveBackgroundColor = caption;
            titleBar.ForegroundColor = text;
            titleBar.InactiveForegroundColor = inactive;
            titleBar.ButtonBackgroundColor = caption;
            titleBar.ButtonInactiveBackgroundColor = caption;
            titleBar.ButtonForegroundColor = text;
            titleBar.ButtonInactiveForegroundColor = inactive;
            int immersiveDark = dark ? 1 : 0;
            DwmSetWindowAttribute(_hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref immersiveDark, sizeof(int));
        }
        catch
        {
        }
    }

    private void PostToPage(string json)
    {
        try
        {
            if (_pageOnViewer && Web.CoreWebView2 is { } core)
            {
                core.PostWebMessageAsJson(json);
            }
        }
        catch
        {
        }
    }

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);
}

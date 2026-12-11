using Microsoft.Extensions.Logging;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Searchlight.Core.Preview;
using Searchlight.Core.Services;

namespace Searchlight.App.Services;

/// <summary>
/// STEP/IGES in the preview panel: only the bundled viewer's CAD kernel can read them, so the panel
/// gets its own small WebView2 with the viewer page in compact mode (no toolbar). Created the first
/// time such a file is shown, never before; it serves exactly one file per load through the same
/// token rules as the preview window, and it cannot reach the network.
/// </summary>
internal sealed class PanelModelViewer
{
    private const string CompactUrl = PreviewFileServer.ViewerOrigin + "/index.html?compact";

    private readonly Grid _host;
    private readonly Func<string> _theme;
    private readonly PreviewSession _session = new();
    private readonly PreviewFileServer _server;
    private WebView2? _web;
    private Task<bool>? _init;
    private TaskCompletionSource? _pageReady;
    private TaskCompletionSource<string?>? _result; // null = loaded, otherwise the error
    private string? _servePath;
    private string? _serveToken;

    public PanelModelViewer(Grid host, Func<string> theme)
    {
        _host = host;
        _theme = theme;
        _server = new PreviewFileServer(token => token == _serveToken && _session.TryResolve(token, out _) ? _servePath : null,
            _session.IsTokenCurrent);
    }

    /// <summary>STEP/IGES up to this size load in the panel; bigger ones show their thumbnail.</summary>
    public const long MaxPanelBytes = 20L * 1024 * 1024;

    public static bool IsStepLike(string? extension) =>
        (extension?.ToLowerInvariant()) is ".step" or ".stp" or ".iges" or ".igs";

    public static bool CanShow(string? extension, long? size) => IsStepLike(extension) && size is > 0 and <= MaxPanelBytes;

    /// <summary>Loads the model; null when shown, otherwise why not (the caller shows the thumbnail instead).</summary>
    public async Task<string?> ShowAsync(string path, string name, long? size, CancellationToken ct)
    {
        if (!await (_init ??= InitializeAsync()) || ct.IsCancellationRequested)
        {
            return "unavailable";
        }
        var web = _web!;
        if (_pageReady is null)
        {
            _pageReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            web.CoreWebView2.Navigate(CompactUrl);
        }
        try
        {
            await _pageReady.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        }
        catch (TimeoutException)
        {
            _pageReady = null;
            return "timeout";
        }

        var request = _session.Begin(path, PreviewKind.Model3D);
        _servePath = path;
        _serveToken = request.Token;
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _result = result;
        var message = new PreviewLoadMessage("load", request.RequestId, PreviewMessages.KindName(PreviewKind.Model3D), request.FileUrl,
            name, Path.GetExtension(path), size, _theme(), new Dictionary<string, string>());
        web.CoreWebView2.PostWebMessageAsJson(PreviewMessages.ToJson(message));
        using (ct.Register(() => result.TrySetCanceled()))
        {
            var error = await result.Task.WaitAsync(TimeSpan.FromSeconds(60));
            if (error is null)
            {
                web.Visibility = Visibility.Visible;
            }
            return error;
        }
    }

    /// <summary>Hides the view and stops serving the file (the page unloads its model to free memory).</summary>
    public void Hide()
    {
        _result?.TrySetCanceled();
        _session.Revoke();
        _serveToken = null;
        _servePath = null;
        if (_web?.CoreWebView2 is { } core)
        {
            _web.Visibility = Visibility.Collapsed;
            core.PostWebMessageAsJson("{\"type\":\"unload\"}");
        }
    }

    public void ApplyTheme()
    {
        _web?.CoreWebView2?.PostWebMessageAsJson($"{{\"type\":\"theme\",\"theme\":\"{_theme()}\"}}");
    }

    private async Task<bool> InitializeAsync()
    {
        try
        {
            var web = new WebView2 { Visibility = Visibility.Collapsed, DefaultBackgroundColor = Colors.Transparent };
            _host.Children.Insert(1, web); // above the 3D peek, below the progress ring and messages
            _web = web;
            var userData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                LocalDatabaseConfig.ApplicationFolderName, "WebView2");
            var env = await CoreWebView2Environment.CreateWithOptionsAsync(string.Empty, userData, new CoreWebView2EnvironmentOptions());
            await web.EnsureCoreWebView2Async(env);
            var core = web.CoreWebView2;
            core.SetVirtualHostNameToFolderMapping(PreviewFileServer.ViewerHost,
                Path.Combine(AppContext.BaseDirectory, "Viewer"), CoreWebView2HostResourceAccessKind.DenyCors);
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) => _server.Handle(core, e);
            core.NavigationStarting += (_, e) =>
            {
                if (!PreviewFileServer.IsAllowedNavigation(e.Uri))
                {
                    e.Cancel = true;
                }
            };
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess)
                {
                    _pageReady = null;
                }
            };
            core.WebMessageReceived += OnMessage;
            core.ProcessFailed += (_, e) =>
            {
                App.Log.Write(LogLevel.Warning, "Peek", $"Panel WebView2 process failed: {e.ProcessFailedKind}");
                _pageReady = null;
                _result?.TrySetResult("crashed");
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
            return true;
        }
        catch (Exception ex)
        {
            App.Log.Write(LogLevel.Warning, "Peek", "WebView2 unavailable for the panel's STEP view", ex);
            return false;
        }
    }

    private void OnMessage(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (!Uri.TryCreate(args.Source, UriKind.Absolute, out var source) || source.Host != PreviewFileServer.ViewerHost)
        {
            return;
        }
        var ev = PreviewMessages.Parse(args.WebMessageAsJson);
        switch (ev?.Type)
        {
            case "ready":
                _pageReady?.TrySetResult();
                break;
            case "loaded" when _session.IsCurrent(ev.RequestId):
                _result?.TrySetResult(null);
                break;
            case "error" when _session.IsCurrent(ev.RequestId):
                _result?.TrySetResult(ev.Message ?? "error");
                break;
        }
    }
}

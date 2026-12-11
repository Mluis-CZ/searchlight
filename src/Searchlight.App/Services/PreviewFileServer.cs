using System.Text;
using Searchlight.Core.Preview;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;

namespace Searchlight.App.Services;

/// <summary>
/// Answers the viewer page's requests for <c>https://file.searchlight/&lt;token&gt;/&lt;name&gt;</c> with the one
/// file the current preview token maps to (byte ranges supported, so video seeking works),
/// and refuses every other host: the page can never reach the internet or another file.
/// </summary>
internal sealed class PreviewFileServer
{
    public const string ViewerHost = "viewer.searchlight";
    public const string ViewerOrigin = "https://" + ViewerHost;

    private readonly Func<string, string?> _resolveToken;
    private readonly Func<string, bool> _isTokenCurrent;
    private bool _loggedBlocked;

    /// <param name="resolveToken">Token → local path to serve, or null when the token is not current.</param>
    /// <param name="isTokenCurrent">Whether the token still belongs to the preview shown (checked while a body is read).</param>
    public PreviewFileServer(Func<string, string?> resolveToken, Func<string, bool> isTokenCurrent)
    {
        _resolveToken = resolveToken;
        _isTokenCurrent = isTokenCurrent;
    }

    public static bool IsAllowedNavigation(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) &&
        (u.Scheme == "about" ||
         (u.Scheme == Uri.UriSchemeHttps && (u.Host == ViewerHost || u.Host == PreviewSession.FileHost)));

    public async void Handle(CoreWebView2 core, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri))
        {
            return;
        }

        if (uri.Host == ViewerHost && uri.Scheme == Uri.UriSchemeHttps)
        {
            return; // served by the virtual host folder mapping
        }

        if (uri.Host != PreviewSession.FileHost || uri.Scheme != Uri.UriSchemeHttps)
        {
            if (uri.Scheme is "http" or "https" or "ws" or "wss")
            {
                if (!_loggedBlocked)
                {
                    _loggedBlocked = true;
                    App.Log.Write(LogLevel.Warning, "Preview", $"Blocked viewer request to {uri.Host} (offline viewer)");
                }
                e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Forbidden", Cors());
            }
            return;
        }

        var deferral = e.GetDeferral();
        try
        {
            e.Response = await RespondAsync(core.Environment, e.Request, uri);
        }
        catch (Exception ex)
        {
            App.Log.Write(LogLevel.Warning, "Preview", "File request failed", ex);
            e.Response = core.Environment.CreateWebResourceResponse(null, 500, "Error", Cors());
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async Task<CoreWebView2WebResourceResponse> RespondAsync(CoreWebView2Environment env, CoreWebView2WebResourceRequest request, Uri uri)
    {
        var method = request.Method.ToUpperInvariant();
        if (method == "OPTIONS")
        {
            return env.CreateWebResourceResponse(null, 204, "No Content",
                Cors() + "Access-Control-Allow-Methods: GET, HEAD\r\nAccess-Control-Allow-Headers: Range\r\nAccess-Control-Max-Age: 600");
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var token = segments.Length > 0 ? segments[0] : string.Empty;
        var path = segments.Length > 0 ? _resolveToken(token) : null;
        if (path is null)
        {
            return env.CreateWebResourceResponse(null, 404, "Not Found", Cors());
        }

        Stream file;
        try
        {
            file = await PreviewFileAccess.OpenWithTimeoutAsync(
                () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                    FileOptions.SequentialScan),
                PreviewFileAccess.StallTimeout, CancellationToken.None);
        }
        catch (TimeoutException)
        {
            return env.CreateWebResourceResponse(null, 504, "Gateway Timeout", Cors());
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return env.CreateWebResourceResponse(null, 404, "Not Found", Cors());
        }
        catch (UnauthorizedAccessException)
        {
            return env.CreateWebResourceResponse(null, 403, "Forbidden", Cors());
        }
        catch (IOException)
        {
            return env.CreateWebResourceResponse(null, 502, "Bad Gateway", Cors());
        }

        var length = file.Length;
        var headers = new StringBuilder(Cors())
            .Append("Content-Type: ").Append(PreviewContentTypes.For(Path.GetExtension(path))).Append("\r\n")
            .Append("Accept-Ranges: bytes\r\n")
            .Append("Cache-Control: no-store\r\n")
            .Append("X-Content-Type-Options: nosniff\r\n");

        string? rangeHeader = request.Headers.Contains("Range") ? request.Headers.GetHeader("Range") : null;
        int status = 200;
        string reason = "OK";
        Stream body = file;
        if (rangeHeader is not null)
        {
            if (HttpRange.TryParse(rangeHeader, length, out var range))
            {
                status = 206;
                reason = "Partial Content";
                body = new SubStream(file, range.Start, range.Length);
                headers.Append("Content-Range: bytes ").Append(range.Start).Append('-').Append(range.End).Append('/').Append(length).Append("\r\n");
                length = range.Length;
            }
            else
            {
                file.Dispose();
                return env.CreateWebResourceResponse(null, 416, "Range Not Satisfiable",
                    Cors() + $"Content-Range: bytes */{length}");
            }
        }

        headers.Append("Content-Length: ").Append(length);
        if (method == "HEAD")
        {
            body.Dispose();
            return env.CreateWebResourceResponse(null, status, reason, headers.ToString());
        }

        // WebView2 reads the response on the UI thread, and reads it to the end even when the page
        // dropped it. Disk reads go to a background prefetcher (UI reads become memory copies), and the
        // stream ends as soon as a newer preview supersedes this one.
        bool IsCurrent() => _isTokenCurrent(token);
        var revocable = new RevocableReadStream(new PrefetchReadStream(body, keepReading: IsCurrent), IsCurrent);
        return env.CreateWebResourceResponse(revocable.AsRandomAccessStream(), status, reason, headers.ToString());
    }

    private static string Cors() =>
        $"Access-Control-Allow-Origin: {ViewerOrigin}\r\nAccess-Control-Expose-Headers: Content-Length, Content-Range, Accept-Ranges\r\n";
}

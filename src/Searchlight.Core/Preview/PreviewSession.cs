using System.Security.Cryptography;

namespace Searchlight.Core.Preview;

/// <summary>One preview load: the page fetches the file from <see cref="FileUrl"/>.</summary>
public sealed record PreviewRequest(int RequestId, string Token, string FileUrl);

/// <summary>
/// Maps the single currently previewed file to a random URL token, so the viewer page can
/// read exactly that file and nothing else. Starting a new preview revokes the old token,
/// and request ids let the host ignore events from a load that was superseded.
/// </summary>
public sealed class PreviewSession
{
    public const string FileHost = "file.searchlight";

    private readonly object _gate = new();
    private int _requestId;
    private string? _token;
    private string? _path;

    public PreviewRequest Begin(string fullPath, PreviewKind kind)
    {
        ArgumentException.ThrowIfNullOrEmpty(fullPath);
        var token = RandomNumberGenerator.GetHexString(32, lowercase: true);
        var fileName = Path.GetFileName(fullPath.TrimEnd('\\', '/'));
        if (string.IsNullOrEmpty(fileName))
        {
            fileName = "file";
        }

        lock (_gate)
        {
            _requestId++;
            _token = token;
            _path = fullPath;
            return new PreviewRequest(_requestId, token, $"https://{FileHost}/{token}/{Uri.EscapeDataString(fileName)}");
        }
    }

    public bool IsCurrent(int requestId)
    {
        lock (_gate)
        {
            return _token is not null && requestId == _requestId;
        }
    }

    /// <summary>Whether this file token still belongs to the preview being shown.</summary>
    public bool IsTokenCurrent(string token)
    {
        lock (_gate)
        {
            return _token is not null && string.Equals(token, _token, StringComparison.Ordinal);
        }
    }

    public bool TryResolve(string token, out string fullPath)
    {
        lock (_gate)
        {
            if (_token is not null && _path is not null && string.Equals(token, _token, StringComparison.Ordinal))
            {
                fullPath = _path;
                return true;
            }
        }

        fullPath = string.Empty;
        return false;
    }

    /// <summary>Drops access to the current file (window hidden / preview replaced by the fallback).</summary>
    public void Revoke()
    {
        lock (_gate)
        {
            _requestId++;
            _token = null;
            _path = null;
        }
    }
}

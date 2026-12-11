using System.Diagnostics;
using System.Text;
using Searchlight.Core.Models;
using Searchlight.Core.Preview;
using Microsoft.Extensions.Logging;

namespace Searchlight.App.Services;

/// <summary>
/// Stage timings of one preview, logged as a single <c>[PreviewPerf]</c> line when it is shown
/// (or fails): host stages (file copy, WebView, viewer page) and the viewer's own (fetch, parse, render).
/// </summary>
internal sealed class PreviewPerf
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly StringBuilder _stages = new();
    private readonly string _what;
    private long _viewerStart = -1;
    private bool _done;

    public PreviewPerf(SearchResult result, PreviewKind kind)
    {
        var size = result.Size is { } bytes ? $"{bytes / 1048576.0:0.0} MB" : "? MB";
        _what = $"{result.Extension} {kind} {size}";
    }

    /// <summary>The viewer request this preview posted (viewer marks are matched to it).</summary>
    public int RequestId { get; set; } = -1;

    public void Mark(string stage) => Append(stage, _clock.ElapsedMilliseconds);

    /// <summary>A viewer stage; <paramref name="ms"/> counts from when the viewer got the file request.</summary>
    public void MarkViewer(string stage, int ms)
    {
        if (_viewerStart < 0)
        {
            _viewerStart = _clock.ElapsedMilliseconds - ms; // first viewer mark: anchor on host time
        }
        Append("viewer " + stage, _viewerStart + ms);
    }

    public void Finish(string outcome)
    {
        if (_done)
        {
            return;
        }
        _done = true;
        Append(outcome, _clock.ElapsedMilliseconds);
        App.Log.Write(LogLevel.Information, "Preview", $"[PreviewPerf] {_what}: {_stages}");
    }

    private void Append(string stage, long atMs)
    {
        if (_done && stage != "shown" && stage != "error")
        {
            return;
        }
        if (_stages.Length > 0)
        {
            _stages.Append(", ");
        }
        _stages.Append(stage).Append(' ').Append(atMs).Append(" ms");
    }
}

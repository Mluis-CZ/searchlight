using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Searchlight.Core.Preview;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Searchlight.App.Services;

/// <summary>
/// Shows a file with the Windows preview handler Explorer's preview pane uses (Word, Excel,
/// PowerPoint, Outlook, …). The handler always runs out of process (Office's own server or
/// prevhost.exe, see <see cref="PreviewHandlerLookup"/>), is driven from a dedicated STA thread
/// so a slow handler never blocks the UI, and every call is bounded by a timeout. It draws into a
/// child window laid over the preview area; the window hides it whenever anything else shows.
/// </summary>
internal sealed class PreviewHandlerHost
{
    /// <summary>A cold Word/Excel start can take several seconds; past this the web fallback is used.</summary>
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan UnloadTimeout = TimeSpan.FromSeconds(5);

    private readonly nint _parent;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _ui;
    private StaThread? _thread;
    private IPreviewHandler? _handler;
    private nint _host;
    private int _generation;

    public PreviewHandlerHost(nint parent, Microsoft.UI.Dispatching.DispatcherQueue ui)
    {
        _parent = parent;
        _ui = ui;
    }

    public bool IsShowing => _handler is not null;

    /// <summary>The registered out-of-process handler for an extension, or null.</summary>
    public static Guid? FindHandler(string? extension)
    {
        try
        {
            return PreviewHandlerLookup.Find(extension, ClassesRoot.Instance);
        }
        catch (Exception ex)
        {
            App.Log.Write(LogLevel.Information, "Preview", $"Preview handler lookup failed for {extension}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Loads <paramref name="path"/> (a local copy) into the handler at <paramref name="bounds"/>
    /// (physical pixels, client coordinates of the window). False when the handler fails, times
    /// out, or a newer request superseded this one; nothing is left on screen then.
    /// </summary>
    public async Task<bool> ShowAsync(Guid clsid, string path, Windows.Graphics.RectInt32 bounds, CancellationToken ct)
    {
        Close();
        var generation = ++_generation;
        var foregroundBefore = GetForegroundWindow();
        var host = CreateWindowExW(0, "Static", null, WS_CHILD | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
            bounds.X, bounds.Y, Math.Max(1, bounds.Width), Math.Max(1, bounds.Height), _parent, 0, 0, 0);
        if (host == 0)
        {
            return false;
        }
        _host = host;
        var thread = _thread ??= new StaThread();
        var rect = new RECT { Right = Math.Max(1, bounds.Width), Bottom = Math.Max(1, bounds.Height) };

        // While Word/Excel start up they may activate a window of their own; no other process
        // may take the foreground meanwhile (released below, or by Windows on the user's next click/Alt).
        var locked = LockSetForegroundWindow(LSFW_LOCK);
        var start = thread.Run(() => Start(clsid, path, host, rect));
        try
        {
            var handler = await start.WaitAsync(StartTimeout, ct);
            if (generation != _generation)
            {
                if (locked)
                {
                    LockSetForegroundWindow(LSFW_UNLOCK);
                }
                _ = thread.Run(() => Release(handler));
                return false;
            }
            _handler = handler;
            SetWindowPos(host, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            _ = KeepForegroundAsync(host, foregroundBefore, generation, locked);
            return true;
        }
        catch (Exception ex)
        {
            if (ex is TimeoutException)
            {
                App.Log.Write(LogLevel.Warning, "Preview", $"Preview handler {clsid:B} did not answer in {StartTimeout.TotalSeconds:0} s");
                _thread = null; // that thread may be stuck in the handler: the next preview gets a fresh one
            }
            else if (ex is not OperationCanceledException)
            {
                App.Log.Write(LogLevel.Information, "Preview", $"Preview handler {clsid:B} failed: {ex.Message}");
            }
            if (locked)
            {
                LockSetForegroundWindow(LSFW_UNLOCK);
            }
            // A late success is released on its own thread; the host window goes now.
            _ = start.ContinueWith(t => thread.Run(() => Release(t.Result)), TaskContinuationOptions.OnlyOnRanToCompletion);
            if (generation == _generation)
            {
                DestroyHost(host);
                _host = 0;
            }
            return false;
        }
    }

    /// <summary>Follows the preview area (window resized, moved between monitors).</summary>
    public void SetBounds(Windows.Graphics.RectInt32 bounds)
    {
        if (_host == 0 || _handler is not { } handler || _thread is not { } thread)
        {
            return;
        }
        MoveWindow(_host, bounds.X, bounds.Y, Math.Max(1, bounds.Width), Math.Max(1, bounds.Height), true);
        var rect = new RECT { Right = Math.Max(1, bounds.Width), Bottom = Math.Max(1, bounds.Height) };
        thread.Run(() =>
        {
            handler.SetRect(ref rect);
            return true;
        });
    }

    /// <summary>
    /// App exit: unload synchronously (at most <paramref name="limit"/>) so Word/Excel's preview
    /// server is released now instead of lingering until COM notices the process is gone.
    /// </summary>
    public void CloseAndWait(TimeSpan limit)
    {
        _generation++;
        var host = _host;
        var handler = _handler;
        _host = 0;
        _handler = null;
        if (host != 0)
        {
            ShowWindow(host, SW_HIDE);
        }
        if (handler is not null && _thread is { } thread)
        {
            try
            {
                thread.Run(() => Release(handler)).Wait(limit);
            }
            catch
            {
            }
        }
        DestroyHost(host);
    }

    /// <summary>Hides at once, then unloads the handler and destroys its window (bounded).</summary>
    public void Close()
    {
        _generation++;
        var host = _host;
        var handler = _handler;
        _host = 0;
        _handler = null;
        if (host == 0)
        {
            return;
        }
        ShowWindow(host, SW_HIDE);
        if (handler is null || _thread is not { } thread)
        {
            DestroyHost(host);
            return;
        }
        _ = thread.Run(() => Release(handler)).WaitAsync(UnloadTimeout).ContinueWith(t =>
        {
            if (t.IsFaulted && t.Exception?.InnerException is TimeoutException)
            {
                _thread = null;
            }
            _ui.TryEnqueue(() => DestroyHost(host));
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// Excel (and sometimes Word) activates a window of its own while it loads the preview, which
    /// would take the keyboard away from the launcher (and hide it). If the handler's process took
    /// the foreground, give it back to whatever had it. Checked a few times: the theft can come late.
    /// </summary>
    private async Task KeepForegroundAsync(nint host, nint before, int generation, bool locked)
    {
        try
        {
            await KeepForegroundCoreAsync(host, before, generation);
        }
        finally
        {
            if (locked)
            {
                LockSetForegroundWindow(LSFW_UNLOCK);
            }
        }
    }

    private async Task KeepForegroundCoreAsync(nint host, nint before, int generation)
    {
        foreach (var delay in new[] { 0, 250, 500, 750, 1000 })
        {
            await Task.Delay(delay);
            if (generation != _generation || before == 0)
            {
                return;
            }
            var now = GetForegroundWindow();
            if (now == before || now == 0)
            {
                continue;
            }
            var child = GetWindow(host, GW_CHILD);
            GetWindowThreadProcessId(now, out var nowPid);
            GetWindowThreadProcessId(child, out var handlerPid);
            // Taken by the handler's process, or by the preview window itself because the handler
            // focused its own child window (cross-process children activate their top-level parent).
            var byHandler = child != 0 && nowPid == handlerPid && nowPid != (uint)Environment.ProcessId;
            var byFocus = now == _parent && before != _parent && GetAsyncKeyState(VK_LBUTTON) >= 0 && GetAsyncKeyState(VK_RBUTTON) >= 0;
            if (!byHandler && !byFocus)
            {
                continue; // the user moved on to something else: leave it
            }
            var thief = GetWindowThreadProcessId(now, out _);
            var me = GetCurrentThreadId();
            AttachThreadInput(me, thief, true);
            var ok = SetForegroundWindow(before);
            AttachThreadInput(me, thief, false);
            App.Log.Write(LogLevel.Information, "Preview", $"Preview handler took the foreground ({(byHandler ? "its process" : "focus in the preview")}); gave it back: {ok && GetForegroundWindow() == before}");
        }
    }

    private static IPreviewHandler Start(Guid clsid, string path, nint host, RECT rect)
    {
        var iid = typeof(IPreviewHandler).GUID;
        Marshal.ThrowExceptionForHR(CoCreateInstance(clsid, 0, CLSCTX_LOCAL_SERVER, iid, out var instance));
        var handler = (IPreviewHandler)instance;
        try
        {
            if (handler is IInitializeWithFile withFile)
            {
                withFile.Initialize(path, STGM_READ);
            }
            else if (handler is IInitializeWithStream withStream)
            {
                Marshal.ThrowExceptionForHR(SHCreateStreamOnFileEx(path, STGM_READ | STGM_SHARE_DENY_NONE, 0, false, 0, out var stream));
                withStream.Initialize(stream, STGM_READ);
            }
            else
            {
                throw new NotSupportedException("handler accepts neither a file nor a stream");
            }
            handler.SetWindow(host, ref rect);
            handler.DoPreview();
            return handler;
        }
        catch
        {
            Release(handler);
            throw;
        }
    }

    private static bool Release(IPreviewHandler handler)
    {
        try
        {
            handler.Unload();
        }
        catch
        {
        }
        try
        {
            Marshal.FinalReleaseComObject(handler);
        }
        catch
        {
        }
        return true;
    }

    private static void DestroyHost(nint host)
    {
        if (host != 0)
        {
            DestroyWindow(host);
        }
    }

    /// <summary>One STA thread; COM calls into the handler queue here. Waits pump COM messages.</summary>
    private sealed class StaThread
    {
        private readonly BlockingCollection<Action> _work = new();

        public StaThread()
        {
            var thread = new Thread(() =>
            {
                foreach (var action in _work.GetConsumingEnumerable())
                {
                    action();
                }
            })
            {
                IsBackground = true,
                Name = "Preview handler",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        public Task<T> Run<T>(Func<T> work)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _work.Add(() =>
            {
                try
                {
                    tcs.SetResult(work());
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            });
            return tcs.Task;
        }
    }

    private sealed class ClassesRoot : IClassesRootReader
    {
        public static readonly ClassesRoot Instance = new();

        public bool KeyExists(string key)
        {
            using var k = Registry.ClassesRoot.OpenSubKey(key);
            return k is not null;
        }

        public string? GetValue(string key, string? name = null)
        {
            using var k = Registry.ClassesRoot.OpenSubKey(key);
            return k?.GetValue(name ?? string.Empty) as string;
        }
    }

    // ---- Interop ----

    private const uint CLSCTX_LOCAL_SERVER = 0x4;
    private const uint STGM_READ = 0x0;
    private const uint STGM_SHARE_DENY_NONE = 0x40;
    private const uint WS_CHILD = 0x40000000;
    private const uint WS_CLIPCHILDREN = 0x02000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;
    private const int SW_HIDE = 0;
    private const uint SWP_NOSIZE = 0x1;
    private const uint SWP_NOMOVE = 0x2;
    private const uint SWP_SHOWWINDOW = 0x40;
    private static readonly nint HWND_TOP = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [ComImport, Guid("8895b1c6-b41f-4c1c-a562-0d564250836f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPreviewHandler
    {
        void SetWindow(nint hwnd, ref RECT rect);
        void SetRect(ref RECT rect);
        void DoPreview();
        void Unload();
        void SetFocus();
        void QueryFocus(out nint hwnd);
        [PreserveSig] int TranslateAccelerator(nint msg);
    }

    [ComImport, Guid("b7d14566-0509-4cce-a71f-0a554233bd9b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInitializeWithFile
    {
        void Initialize([MarshalAs(UnmanagedType.LPWStr)] string path, uint mode);
    }

    [ComImport, Guid("b824b49d-22ac-4161-ac8a-9916e8fa3f7f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IInitializeWithStream
    {
        void Initialize(IStream stream, uint mode);
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out object instance);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateStreamOnFileEx(string path, uint mode, uint attributes, bool create, nint template, out IStream stream);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string? windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hwnd);

    private const uint GW_CHILD = 5;
    private const int VK_LBUTTON = 0x01;
    private const int VK_RBUTTON = 0x02;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    private const uint LSFW_LOCK = 1;
    private const uint LSFW_UNLOCK = 2;

    [DllImport("user32.dll")]
    private static extern bool LockSetForegroundWindow(uint code);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hwnd, uint cmd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool on);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hwnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool MoveWindow(nint hwnd, int x, int y, int width, int height, bool repaint);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
}

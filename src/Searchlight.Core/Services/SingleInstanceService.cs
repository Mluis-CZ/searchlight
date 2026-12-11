using System.IO.Pipes;

namespace Searchlight.Core.Services;

public sealed class SingleInstanceService : ISingleInstanceService
{
    private const string DefaultMutexName = @"Local\Searchlight_SingleInstance_Mutex_v4";
    private const string DefaultPipeName = "Searchlight_SingleInstance_ActivationPipe_v4";

    private readonly string _mutexName;
    private readonly string _pipeName;
    private Mutex? _mutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _listenerCts;

    public event EventHandler? SecondInstanceActivated;

    public SingleInstanceService(string? mutexName = null, string? pipeName = null)
    {
        _mutexName = mutexName ?? DefaultMutexName;
        // Pipe names are machine-wide: tie it to this user so another session on the same PC
        // (terminal server) can neither activate nor squat this user's instance.
        _pipeName = pipeName ?? DefaultPipeName + "_" + CurrentUserTag();
    }

    public bool TryAcquirePrimaryInstance()
    {
        if (_ownsMutex)
        {
            return true;
        }

        _mutex = new Mutex(initiallyOwned: true, _mutexName, out bool createdNew);
        _ownsMutex = createdNew;

        if (_ownsMutex)
        {
            StartActivationPipeServer();
        }

        return _ownsMutex;
    }

    public async Task NotifyPrimaryInstanceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            await client.ConnectAsync(1000, cancellationToken).ConfigureAwait(false);
            await using var writer = new StreamWriter(client) { AutoFlush = true };
            await writer.WriteLineAsync("ACTIVATE").ConfigureAwait(false);
        }
        catch
        {
            // Ignore if primary instance is shutting down or unreachable
        }
    }

    private void StartActivationPipeServer()
    {
        _listenerCts = new CancellationTokenSource();
        var token = _listenerCts.Token;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        _pipeName,
                        PipeDirection.In,
                        maxNumberOfServerInstances: 1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                    await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                    using var reader = new StreamReader(server);
                    var message = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (string.Equals(message, "ACTIVATE", StringComparison.Ordinal))
                    {
                        SecondInstanceActivated?.Invoke(this, EventArgs.Empty);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(150, token).ConfigureAwait(false);
                }
            }
        }, token);
    }

    private static string CurrentUserTag()
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            if (identity.User is { } sid)
            {
                return sid.Value;
            }
        }
        return Environment.UserName;
    }

    public void Dispose()
    {
        _listenerCts?.Cancel();
        _listenerCts?.Dispose();
        _listenerCts = null;

        if (_ownsMutex && _mutex is not null)
        {
            try
            {
                _mutex.ReleaseMutex();
            }
            catch (ApplicationException)
            {
            }
            _ownsMutex = false;
        }

        _mutex?.Dispose();
        _mutex = null;
    }
}

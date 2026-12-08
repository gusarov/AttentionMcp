using System.IO.Pipes;

namespace AttentionMcp.Core;

/// <summary>
/// Line-delimited JSON request/reply server over a named pipe restricted to the current user.
/// One command per connection.
/// </summary>
public sealed class AttentionPipeServer : IAsyncDisposable
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromHours(1);

    private readonly AttentionEndpoint _endpoint;
    private readonly AttentionRequestStore _store;
    private readonly IpcSerializer _serializer;
    private readonly LoopGuard? _guard;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptLoop;

    public AttentionPipeServer(AttentionEndpoint endpoint, AttentionRequestStore store, IpcSerializer serializer, LoopGuard? guard = null)
    {
        _endpoint = endpoint;
        _store = store;
        _serializer = serializer;
        _guard = guard;
    }

    public event EventHandler? ShutdownRequested;

    /// <summary>Raised for unexpected listener errors; the listener keeps running.</summary>
    public event EventHandler<Exception>? Faulted;

    public void Start() => _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_acceptLoop is not null)
        {
            await _acceptLoop.ConfigureAwait(false);
        }

        _cts.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = new NamedPipeServerStream(
                    _endpoint.PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // E.g. the name is held by another process; keep trying instead of dying silently.
                Faulted?.Invoke(this, ex);
                await Task.Delay(ex is IOException ? 250 : 5000, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                continue;
            }

            try
            {
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => HandleConnectionAsync(pipe, cancellationToken), CancellationToken.None);
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        await using (pipe.ConfigureAwait(false))
        {
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            try
            {
                using var reader = new StreamReader(pipe, _serializer.Encoding, false, 4096, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, _serializer.Encoding, 4096, leaveOpen: true);

                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    return;
                }

                // Clients send exactly one line, so a completed read means they disconnected;
                // that cancels long waits and loop-guard holds for abandoned calls.
                _ = WatchDisconnectAsync(pipe, connection);

                IpcReply reply;
                try
                {
                    reply = await DispatchAsync(_serializer.Deserialize<IpcCommand>(line), connection.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    reply = new IpcReply { Ok = false, Error = ex.Message };
                }

                await writer.WriteLineAsync(_serializer.Serialize(reply).AsMemory(), connection.Token).ConfigureAwait(false);
                await writer.FlushAsync(connection.Token).ConfigureAwait(false);
                if (OperatingSystem.IsWindows())
                {
                    pipe.WaitForPipeDrain();
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // Client went away or host is shutting down.
            }
            finally
            {
                await connection.CancelAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task WatchDisconnectAsync(NamedPipeServerStream pipe, CancellationTokenSource connection)
    {
        try
        {
            await pipe.ReadAsync(new byte[1], connection.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }

        try
        {
            await connection.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task<IpcReply> DispatchAsync(IpcCommand command, CancellationToken cancellationToken)
    {
        switch (command.Op)
        {
            case IpcOperation.Ping:
                return new IpcReply { Ok = true };

            case IpcOperation.Submit:
                var request = (command.Request ?? throw new InvalidDataException("Submit requires a request.")) with { IsSystem = false };
                var verdict = _guard is null ? GuardVerdict.Allow : await _guard.CheckAsync(request, cancellationToken).ConfigureAwait(false);
                return verdict.Allowed
                    ? new IpcReply { Ok = true, Response = _store.Submit(request).Response }
                    : new IpcReply { Ok = false, Error = verdict.Error, Code = "rate_limited" };

            case IpcOperation.Wait:
                var wait = TimeSpan.FromSeconds(Math.Clamp(command.WaitSeconds, 0, MaxWait.TotalSeconds));
                AttentionResponse? response;
                try
                {
                    response = await _store.WaitAsync(RequireId(command), wait, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (command.CancelOnDisconnect && !_cts.IsCancellationRequested)
                {
                    // The waiting client is gone (e.g. Claude Code killed its hook after the user answered in the terminal).
                    _store.TryResolve(command.RequestId!, AttentionStatus.Cancelled, null, "The client stopped waiting.", "agent");
                    throw;
                }

                return Found(command, response);

            case IpcOperation.Cancel:
                var id = RequireId(command);
                if (_store.Get(id)?.Request.IsSystem == true)
                {
                    return new IpcReply { Ok = false, Error = $"Request '{id}' belongs to the host and cannot be cancelled." };
                }

                _store.TryResolve(id, AttentionStatus.Cancelled, null, command.Reason, "agent");
                return Found(command, _store.Get(id)?.Response);

            case IpcOperation.List:
                return new IpcReply { Ok = true, Records = _store.List(command.PendingOnly).Where(r => !r.Request.IsSystem).ToList() };

            case IpcOperation.Shutdown:
                ShutdownRequested?.Invoke(this, EventArgs.Empty);
                return new IpcReply { Ok = true };

            default:
                throw new InvalidDataException($"Unknown operation '{command.Op}'.");
        }
    }

    private static string RequireId(IpcCommand command) =>
        string.IsNullOrWhiteSpace(command.RequestId)
            ? throw new InvalidDataException($"{command.Op} requires a request id.")
            : command.RequestId;

    private static IpcReply Found(IpcCommand command, AttentionResponse? response) =>
        response is null
            ? new IpcReply { Ok = false, Error = $"Unknown request id '{command.RequestId}'." }
            : new IpcReply { Ok = true, Response = response };
}

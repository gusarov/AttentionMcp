using System.IO.Pipes;

namespace AttentionMcp.Core;

public interface IHostLauncher
{
    void Launch();
}

public sealed class AttentionHostUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>Client side of <see cref="AttentionPipeServer"/>; starts the host on demand.</summary>
public sealed class AttentionClient
{
    /// <summary>How long a host that was just started gets to open its pipe.</summary>
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(20);

    private readonly AttentionEndpoint _endpoint;
    private readonly IpcSerializer _serializer;
    private readonly IHostLauncher? _launcher;

    public AttentionClient(AttentionEndpoint endpoint, IpcSerializer serializer, IHostLauncher? launcher)
    {
        _endpoint = endpoint;
        _serializer = serializer;
        _launcher = launcher;
    }

    public Task<IpcReply> SubmitAsync(AttentionRequest request, CancellationToken cancellationToken) =>
        SendAsync(new IpcCommand { Op = IpcOperation.Submit, Request = request }, launchIfMissing: true, cancellationToken);

    public Task<IpcReply> WaitAsync(string requestId, int waitSeconds, CancellationToken cancellationToken) =>
        SendAsync(new IpcCommand { Op = IpcOperation.Wait, RequestId = requestId, WaitSeconds = waitSeconds }, launchIfMissing: false, cancellationToken);

    /// <summary>Waits for the answer; the request is cancelled if this process goes away before then.</summary>
    public Task<IpcReply> WaitOwnedAsync(string requestId, int waitSeconds, CancellationToken cancellationToken) =>
        SendAsync(new IpcCommand { Op = IpcOperation.Wait, RequestId = requestId, WaitSeconds = waitSeconds, CancelOnDisconnect = true }, launchIfMissing: false, cancellationToken);

    public Task<IpcReply> CancelAsync(string requestId, string? reason, CancellationToken cancellationToken) =>
        SendAsync(new IpcCommand { Op = IpcOperation.Cancel, RequestId = requestId, Reason = reason }, launchIfMissing: false, cancellationToken);

    public Task<IpcReply> ListAsync(bool pendingOnly, CancellationToken cancellationToken) =>
        SendAsync(new IpcCommand { Op = IpcOperation.List, PendingOnly = pendingOnly }, launchIfMissing: false, cancellationToken);

    public Task<IpcReply> PingAsync(bool launchIfMissing, CancellationToken cancellationToken) =>
        SendAsync(new IpcCommand { Op = IpcOperation.Ping }, launchIfMissing, cancellationToken);

    /// <summary>Blocks until the host's hub stream sees mail that may be for this agent, or the wait ends.</summary>
    public Task<IpcReply> WaitMailAsync(string agentKey, DateTimeOffset since, int waitSeconds, CancellationToken cancellationToken) =>
        SendAsync(new IpcCommand { Op = IpcOperation.WaitMail, AgentKey = agentKey, Since = since, WaitSeconds = waitSeconds }, launchIfMissing: false, cancellationToken);

    public Task<IpcReply> ShutdownAsync(CancellationToken cancellationToken) =>
        SendAsync(new IpcCommand { Op = IpcOperation.Shutdown }, launchIfMissing: false, cancellationToken);

    public async Task<IpcReply> SendAsync(IpcCommand command, bool launchIfMissing, CancellationToken cancellationToken)
    {
        var pipe = await ConnectAsync(launchIfMissing, cancellationToken).ConfigureAwait(false);
        await using (pipe.ConfigureAwait(false))
        {
            using var reader = new StreamReader(pipe, _serializer.Encoding, false, 4096, leaveOpen: true);
            await using var writer = new StreamWriter(pipe, _serializer.Encoding, 4096, leaveOpen: true);

            await writer.WriteLineAsync(_serializer.Serialize(command).AsMemory(), cancellationToken).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);

            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new AttentionHostUnavailableException("Attention host closed the connection without replying.");
            return _serializer.Deserialize<IpcReply>(line);
        }
    }

    private async Task<NamedPipeClientStream> ConnectAsync(bool launchIfMissing, CancellationToken cancellationToken)
    {
        var pipe = await TryConnectAsync(1000, cancellationToken).ConfigureAwait(false);
        if (pipe is not null)
        {
            return pipe;
        }

        if (!launchIfMissing || _launcher is null)
        {
            throw new AttentionHostUnavailableException("Attention host is not running.");
        }

        try
        {
            _launcher.Launch();
        }
        catch (Exception ex)
        {
            throw new AttentionHostUnavailableException($"Failed to start the attention host: {ex.Message}", ex);
        }

        var deadline = DateTime.UtcNow + StartupTimeout;
        while (DateTime.UtcNow < deadline)
        {
            pipe = await TryConnectAsync(1000, cancellationToken).ConfigureAwait(false);
            if (pipe is not null)
            {
                return pipe;
            }
        }

        throw new AttentionHostUnavailableException("Attention host did not start listening in time.");
    }

    private async Task<NamedPipeClientStream?> TryConnectAsync(int timeoutMs, CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(
            ".",
            _endpoint.PipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
            return pipe;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            if (ex is IOException)
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }

            return null;
        }
    }
}

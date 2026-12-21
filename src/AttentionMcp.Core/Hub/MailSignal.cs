using System.Diagnostics;
using System.Text.Json;

namespace AttentionMcp.Core.Hub;

/// <summary>What <see cref="AgentMailWaiter"/> waits on between inbox reads when a local host relays the hub's mail events.</summary>
public interface IMailSignal
{
    /// <returns>True when mail may have arrived since <paramref name="since"/>, false on timeout, null when there is no relay.</returns>
    Task<bool?> WaitAsync(DateTimeOffset since, TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>The local attention host's <see cref="AgentMailRelay"/>, over the pipe.</summary>
public sealed class HostMailSignal : IMailSignal
{
    private readonly AttentionClient _client;
    private readonly string _agentKey;
    private readonly HostStopMarker? _stopped;

    /// <param name="stopped">When given, a missing host is started again unless the user stopped it on purpose.</param>
    public HostMailSignal(AttentionClient client, string agentKey, HostStopMarker? stopped = null)
    {
        _client = client;
        _agentKey = agentKey;
        _stopped = stopped;
    }

    /// <summary>
    /// The hub's key for this agent: machine/local_… for a desktop session, machine/claude-code/… from a session id; null
    /// for neither (the hub would key it by client name, which the relay can't match).
    /// </summary>
    public static string? AgentKey(string machine, AgentIdentity agent)
    {
        var name = agent.Link is { } link ? link[(link.IndexOf('=', StringComparison.Ordinal) + 1)..] : agent.Id;
        return name is null ? null : $"{machine}/{name}".ToLowerInvariant();
    }

    public async Task<bool?> WaitAsync(DateTimeOffset since, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            var reply = await _client.WaitMailAsync(_agentKey, since, (int)Math.Ceiling(timeout.TotalSeconds), cancellationToken).ConfigureAwait(false);
            return reply.Ok ? reply.MailArrived ?? false : null;
        }
        catch (Exception ex) when (ex is AttentionHostUnavailableException or IOException or TimeoutException or InvalidDataException or JsonException)
        {
            // Tolerable: no host, or an older one; wait-mail long-polls the hub instead.
            Trace.TraceWarning($"wait-mail: no local relay, polling the hub: {ex}");
            // Not there at all, or it went away while this waiter was connected to it.
            if (ex is AttentionHostUnavailableException or IOException)
            {
                await ReviveAsync(cancellationToken).ConfigureAwait(false);
            }

            return null;
        }
    }

    /// <summary>
    /// The watchdog: every waiting session looks for the host every couple of minutes, so one of them starts it again when
    /// it died. Without the host there are no popups on this PC and nothing pushes unread mail.
    /// </summary>
    private async Task ReviveAsync(CancellationToken cancellationToken)
    {
        if (_stopped is null || _stopped.IsSet)
        {
            return;
        }

        try
        {
            await _client.PingAsync(launchIfMissing: true, cancellationToken).ConfigureAwait(false);
            Trace.TraceInformation("wait-mail: the attention host was not running and was started again.");
        }
        catch (Exception ex) when (ex is AttentionHostUnavailableException or IOException or TimeoutException or InvalidDataException or JsonException)
        {
            // Tolerable: the next round, or another session's waiter, tries again; mail still comes from the hub.
            Trace.TraceWarning($"wait-mail: could not start the attention host: {ex}");
        }
    }
}

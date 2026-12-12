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

    public HostMailSignal(AttentionClient client, string agentKey)
    {
        _client = client;
        _agentKey = agentKey;
    }

    /// <summary>The hub's key for a Claude desktop session on this PC, e.g. x/local_…; null without a session link.</summary>
    public static string? AgentKey(string machine, string? sessionLink)
    {
        if (sessionLink is null || !SessionLinks.IsAllowed(sessionLink))
        {
            return null;
        }

        var session = sessionLink[(sessionLink.IndexOf('=', StringComparison.Ordinal) + 1)..];
        return $"{machine.ToLowerInvariant()}/{session}";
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
            return null;
        }
    }
}

using System.Diagnostics;
using System.Net;

namespace AttentionMcp.Core.Hub;

/// <summary>
/// <c>wait-mail</c>: waits for this agent's mail on the hub, prints it and exits, so a Claude Code background task wakes the
/// session when mail arrives. Messages are peeked, printed, and only then acknowledged, so a message is never marked read
/// without having been delivered. With a local host on the hub (<see cref="IMailSignal"/>) it waits there between quick inbox
/// reads instead of holding a long-poll on the hub; without one it long-polls the hub.
/// </summary>
public sealed class AgentMailWaiter
{
    /// <summary>The longest single long-poll the hub accepts.</summary>
    public static readonly TimeSpan MaxPoll = TimeSpan.FromSeconds(600);

    private static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    /// <summary>The longest wait on the host before reading the inbox again anyway.</summary>
    public static readonly TimeSpan RelayWait = TimeSpan.FromMinutes(2);

    private readonly HubClient _client;
    private readonly TimeProvider _time;
    private readonly IMailSignal? _signal;

    public AgentMailWaiter(HubClient client, TimeProvider time, IMailSignal? signal = null)
    {
        _client = client;
        _time = time;
        _signal = signal;
    }

    /// <param name="agentOnly">Only mail for this agent's key and alias; mail for the whole machine stays for check_inbox.</param>
    /// <param name="timeout">How long to wait in all; null waits until mail arrives.</param>
    /// <param name="quietTimeout">Print nothing on timeout (the Stop hook, whose output only matters when mail arrives).</param>
    /// <returns>How many messages were delivered; 0 when the wait timed out (and "no mail" was printed).</returns>
    public async Task<int> WaitAsync(TextWriter output, bool agentOnly, TimeSpan? timeout, CancellationToken cancellationToken, bool quietTimeout = false)
    {
        var deadline = timeout is { } t ? _time.GetUtcNow() + t : (DateTimeOffset?)null;
        var failures = 0;
        var skipRelay = false;
        while (true)
        {
            var remaining = deadline is { } d ? d - _time.GetUtcNow() : MaxPoll;
            if (remaining <= TimeSpan.Zero)
            {
                if (quietTimeout)
                {
                    return 0;
                }

                await output.WriteLineAsync("no mail").ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                return 0;
            }

            var viaRelay = _signal is not null && !skipRelay;
            skipRelay = false;
            var since = _time.GetUtcNow();
            IReadOnlyList<HubMessage> messages;
            try
            {
                var wait = viaRelay ? 0 : (int)Math.Ceiling(Math.Min(remaining.TotalSeconds, MaxPoll.TotalSeconds));
                messages = await _client.InboxAsync(wait, peek: true, agentOnly, cancellationToken).ConfigureAwait(false);
                failures = 0;
            }
            catch (Exception ex) when (IsTransient(ex) && !cancellationToken.IsCancellationRequested)
            {
                // Tolerable: the hub may be redeploying or the network may blip; nothing was read, so retry after a pause.
                var pause = Backoff[Math.Min(failures++, Backoff.Length - 1)];
                Trace.TraceWarning($"wait-mail: inbox poll failed, retrying in {pause.TotalSeconds:0}s: {ex}");
                await Task.Delay(pause, _time, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (messages.Count == 0)
            {
                if (viaRelay)
                {
                    var relayWait = remaining < RelayWait ? remaining : RelayWait;
                    var arrived = await _signal!.WaitAsync(since, relayWait, cancellationToken).ConfigureAwait(false);

                    // No relay (no host, an older host, or its stream is down): the next round long-polls the hub.
                    skipRelay = arrived is null;
                }

                continue;
            }

            var ordered = messages.OrderBy(m => m.CreatedAt).ToList();
            foreach (var message in ordered)
            {
                await output.WriteLineAsync(Format(message)).ConfigureAwait(false);
            }

            // A failed write throws above, before anything is acknowledged, so the mail stays unread on the hub.
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            foreach (var message in ordered)
            {
                // False means someone else already read it (409), which is just as done.
                await _client.AckAsync(message.Id, cancellationToken).ConfigureAwait(false);
            }

            return ordered.Count;
        }
    }

    /// <summary>One message as the session reads it: a header line naming the sender and how to reply, then the text.</summary>
    public static string Format(HubMessage message)
    {
        var from = Safe(message.From);
        var sender = string.IsNullOrWhiteSpace(message.FromName) ? from : Safe(message.FromName);
        var id = Safe(message.Id);
        var text = string.Join('\n', message.Text.Replace("\r\n", "\n").Split('\n').Select(Defang));
        return $"[agent mail from {sender} ({from}), id {id}, reply with send_message to={from} replyTo={id}]\n{text}";
    }

    /// <summary>4xx other than 408/429 means a setup problem (token, address) that retrying won't fix.</summary>
    private static bool IsTransient(Exception ex) => ex switch
    {
        HubException { Status: null } => true,
        HubException { Status: { } status } => status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500,
        OperationCanceledException => true, // HttpClient's own timeout; the caller's cancellation is excluded by the filter.
        IOException => true,
        _ => false,
    };

    /// <summary>Sender-controlled header values may not close the header or start a new line.</summary>
    private static string Safe(string value) =>
        new(value.Select(c => c is '[' or ']' or '\r' or '\n' ? '_' : c).ToArray());

    /// <summary>A line of text may not pass itself off as the header of another message.</summary>
    private static string Defang(string line) =>
        line.TrimStart().StartsWith("[agent mail", StringComparison.OrdinalIgnoreCase) ? "> " + line : line;
}

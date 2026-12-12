using System.Diagnostics;

namespace AttentionMcp.Core.Hub;

/// <summary>
/// Mail sent to this PC as a whole goes to whichever agent here reads it first. If none has after <see cref="Grace"/>, the
/// user gets a popup with it. The notifier only peeks: acknowledging would take the mail away from every agent on this PC.
/// </summary>
public sealed class UnclaimedMailNotifier
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(3);

    private const int MaxText = 1500;

    private readonly HubClient _client;
    private readonly AttentionRequestStore _store;
    private readonly string _machine;
    private readonly TimeProvider _time;

    public UnclaimedMailNotifier(HubClient client, AttentionRequestStore store, string machine, TimeProvider time)
    {
        _client = client;
        _store = store;
        _machine = machine;
        _time = time;
    }

    /// <summary>A <c>message</c> event; returns the check started for mail to this machine, or null for other mail.</summary>
    public Task? Observe(HubMessage message, CancellationToken cancellationToken) =>
        string.Equals(message.To, _machine, StringComparison.OrdinalIgnoreCase)
            ? CheckLaterAsync(message, cancellationToken)
            : null;

    private async Task CheckLaterAsync(HubMessage message, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Grace, _time, cancellationToken).ConfigureAwait(false);
            var unread = await _client.InboxAsync(0, peek: true, agentOnly: false, cancellationToken).ConfigureAwait(false);
            if (!unread.Any(m => m.Id == message.Id && m.ReadAt is null))
            {
                return;
            }

            var sender = string.IsNullOrWhiteSpace(message.FromName) ? message.From : $"{message.FromName} ({message.From})";
            var text = message.Text.Length > MaxText ? message.Text[..MaxText] + "…" : message.Text;
            _store.Submit(new AttentionRequest
            {
                Kind = AttentionKind.Notify,
                Title = $"Unclaimed mail for {_machine} from {message.FromName ?? message.From}",
                Message = $"{text}\n\n*From {sender}. No agent on this PC has read it yet; an agent here picks it up with `check_inbox`.*",
                Level = AttentionLevel.Info,
                Source = "agent mail",
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (HubException ex)
        {
            // Tolerable: the popup is a courtesy; the mail stays in the inbox, and the hub's 30-minute reminder still comes.
            Trace.TraceWarning($"Unclaimed mail check failed for {message.Id}: {ex}");
        }
    }
}

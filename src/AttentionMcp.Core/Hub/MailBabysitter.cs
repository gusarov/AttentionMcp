using System.Diagnostics;

namespace AttentionMcp.Core.Hub;

/// <summary>
/// Pushes agent mail that a Claude desktop session on this PC did not pick up. A session normally gets its mail from its own
/// Stop hook; when mail is still unread after <see cref="Grace"/>, for whatever reason (the session's process stopped, it has
/// no hook, the hook hit its cap), this asks the PC's babysitter session to wake it. The babysitter is an open desktop
/// session that holds the alias <see cref="Alias"/>; it wakes the target with the desktop app's own session message, which
/// is the only way that keeps the target a normal desktop session. Without a babysitter this does nothing.
/// </summary>
public sealed class MailBabysitter
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(3);

    /// <summary>One push per session in this time: a woken session reads its whole inbox.</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);

    /// <summary>Pushes per hour for the whole PC, so two agents mailing each other can't spin sessions up forever.</summary>
    public const int MaxPerHour = 20;

    /// <summary>The first line of a push request: the word, then the desktop session id to wake.</summary>
    public const string Verb = "PUSH";

    private readonly HubClient _host;
    private readonly Func<AgentIdentity, HubClient> _asSession;
    private readonly string _machine;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _lastPush = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<DateTimeOffset> _pushes = new();

    /// <param name="host">Lists agents and sends the push request, as this PC's host.</param>
    /// <param name="asSession">A client that reads the hub as the given desktop session, to peek at its inbox.</param>
    public MailBabysitter(HubClient host, Func<AgentIdentity, HubClient> asSession, string machine, TimeProvider time)
    {
        _host = host;
        _asSession = asSession;
        _machine = machine;
        _time = time;
    }

    /// <summary>The alias this PC's babysitter session claims, e.g. <c>babysitter-x</c>.</summary>
    public static string Alias(string machine) => "babysitter-" + HubTokenIssuer.Label(machine);

    /// <summary>The desktop session id in an agent key of this PC (<c>X/local_…</c>), or null for any other address.</summary>
    public static string? SessionOf(string to, string machine)
    {
        var slash = to.IndexOf('/');
        if (slash < 0 || !string.Equals(to[..slash], machine, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var id = to[(slash + 1)..];
        return SessionLinks.ForDesktopSession(id) is null ? null : id;
    }

    /// <summary>A <c>message</c> event; returns the check started for mail to a desktop session here, or null for other mail.</summary>
    public Task? Observe(HubMessage message, CancellationToken cancellationToken) =>
        SessionOf(message.To, _machine) is { } session ? CheckLaterAsync(message, session, cancellationToken) : null;

    private async Task CheckLaterAsync(HubMessage message, string session, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Grace, _time, cancellationToken).ConfigureAwait(false);

            var link = SessionLinks.ForDesktopSession(session)!;
            var unread = await _asSession(AgentIdentity.Create(link, null)).InboxAsync(0, peek: true, agentOnly: true, cancellationToken).ConfigureAwait(false);
            if (!unread.Any(m => m.Id == message.Id && m.ReadAt is null))
            {
                return;
            }

            var alias = Alias(_machine);
            var agents = await _host.AgentsAsync(cancellationToken).ConfigureAwait(false);
            var sitter = agents.FirstOrDefault(a => string.Equals(a.Alias, alias, StringComparison.OrdinalIgnoreCase));
            if (sitter is null)
            {
                Trace.TraceInformation($"Mail {message.Id} for {message.To} is unread, and no session holds the alias {alias}: not pushed.");
                return;
            }

            if (string.Equals(sitter.Key, message.To, StringComparison.OrdinalIgnoreCase) || !Admit(session))
            {
                // The babysitter can't wake itself; and past the cooldown or the hourly cap, the hub's 30-minute reminder is the net.
                return;
            }

            await _host.SendMessageAsync(
                alias,
                $"{Verb} {session}\n{unread.Count} unread agent mail for this desktop session, the oldest unread for {Grace.TotalMinutes:0} minutes or more. Sent by the Attention host on {_machine}.",
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (HubException ex)
        {
            // Tolerable: the push is a second net; the mail stays in the inbox, and the hub's 30-minute reminder still comes.
            Trace.TraceWarning($"Mail push check failed for {message.Id}: {ex}");
        }
    }

    /// <summary>Whether this session may be pushed now; counts the push when it may.</summary>
    private bool Admit(string session)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            while (_pushes.Count > 0 && now - _pushes.Peek() >= TimeSpan.FromHours(1))
            {
                _pushes.Dequeue();
            }

            if (_pushes.Count >= MaxPerHour || (_lastPush.TryGetValue(session, out var last) && now - last < Cooldown))
            {
                return false;
            }

            _lastPush[session] = now;
            _pushes.Enqueue(now);
            return true;
        }
    }
}

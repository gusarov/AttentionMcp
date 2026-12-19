using System.Diagnostics;

namespace AttentionMcp.Core.Hub;

/// <summary>
/// Pushes agent mail that a session on this PC did not pick up. A Claude session normally gets its mail from its own Stop
/// hook, and a Codex or Copilot session only when it asks; when mail is still unread after <see cref="Grace"/>, for
/// whatever reason, this asks the babysitter session of that session's kind to wake it. A babysitter is an open session
/// of the same program that holds the alias in <see cref="WakeTarget.Alias"/>: Claude's wakes its target with the desktop
/// app's own session message, Codex's and Copilot's by resuming the session from the command line. Without a babysitter
/// this does nothing.
/// </summary>
public sealed class MailBabysitter
{
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(3);

    /// <summary>One push per session in this time: a woken session reads its whole inbox.</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);

    /// <summary>Pushes per hour for the whole PC, so two agents mailing each other can't spin sessions up forever.</summary>
    public const int MaxPerHour = 20;

    /// <summary>The first line of a push request: the word, then <see cref="WakeTarget.PushId"/> of the session to wake.</summary>
    public const string Verb = "PUSH";

    private readonly HubClient _host;
    private readonly Func<AgentIdentity, HubClient> _asSession;
    private readonly string _machine;
    private readonly TimeProvider _time;
    private readonly DirectWaker? _direct;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _lastPush = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<DateTimeOffset> _pushes = new();

    /// <param name="host">Lists agents and sends the push request, as this PC's host.</param>
    /// <param name="asSession">A client that reads the hub as the given desktop session, to peek at its inbox.</param>
    /// <param name="direct">Wakes a session from the command line, where the user switched that on; tried before the babysitter.</param>
    public MailBabysitter(HubClient host, Func<AgentIdentity, HubClient> asSession, string machine, TimeProvider time, DirectWaker? direct = null)
    {
        _direct = direct;
        _host = host;
        _asSession = asSession;
        _machine = machine;
        _time = time;
    }

    /// <summary>The alias this PC's Claude babysitter session claims, e.g. <c>babysitter-x</c>.</summary>
    public static string Alias(string machine) => "babysitter-" + HubTokenIssuer.Label(machine);

    /// <summary>The desktop session id in an agent key of this PC (<c>X/local_…</c>), or null for any other address.</summary>
    public static string? SessionOf(string to, string machine) =>
        HarnessSessions.TargetOf(to, machine) is { Harness: Harness.Claude } target ? target.Session : null;

    /// <summary>A <c>message</c> event; returns the check started for mail to a session here that can be woken, or null for other mail.</summary>
    public Task? Observe(HubMessage message, CancellationToken cancellationToken) =>
        HarnessSessions.TargetOf(message.To, _machine) is { } target ? CheckLaterAsync(message, target, cancellationToken) : null;

    private async Task CheckLaterAsync(HubMessage message, WakeTarget target, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Grace, _time, cancellationToken).ConfigureAwait(false);

            var unread = await _asSession(target.Identity).InboxAsync(0, peek: true, agentOnly: true, cancellationToken).ConfigureAwait(false);
            if (!unread.Any(m => m.Id == message.Id && m.ReadAt is null))
            {
                return;
            }

            var alias = target.Alias;
            var direct = _direct?.CommandFor(target) is not null;
            var agents = await _host.AgentsAsync(cancellationToken).ConfigureAwait(false);
            var sitter = agents.FirstOrDefault(a => string.Equals(a.Alias, alias, StringComparison.OrdinalIgnoreCase));
            if (sitter is null && !direct)
            {
                Trace.TraceInformation($"Mail {message.Id} for {message.To} is unread, and no session holds the alias {alias}: not pushed.");
                return;
            }

            if (!Admit(target.PushId))
            {
                // Past the cooldown or the hourly cap, the hub's 30-minute reminder is the net.
                return;
            }

            if (direct && await _direct!.WakeAsync(target, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            if (sitter is null || string.Equals(sitter.Key, message.To, StringComparison.OrdinalIgnoreCase))
            {
                // No babysitter to fall back to, or it is the session itself: it can't wake itself.
                return;
            }

            await _host.SendMessageAsync(
                alias,
                $"{Verb} {target.PushId}\n{unread.Count} unread agent mail for this session, the oldest unread for {Grace.TotalMinutes:0} minutes or more. Sent by the Attention host on {_machine}.",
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

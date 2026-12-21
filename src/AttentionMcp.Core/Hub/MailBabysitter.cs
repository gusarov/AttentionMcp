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
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _lastPush = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<DateTimeOffset> _pushes = new();

    /// <param name="host">Lists agents and sends the push request, as this PC's host.</param>
    /// <param name="asSession">A client that reads the hub as the given desktop session, to peek at its inbox.</param>
    /// <param name="direct">Wakes a session from the command line, where the user switched that on; tried before the babysitter.</param>
    public MailBabysitter(HubClient host, Func<AgentIdentity, HubClient> asSession, string machine, TimeProvider time, DirectWaker? direct = null, Action<string>? log = null)
    {
        _log = log ?? (_ => { });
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

    /// <summary>
    /// A <c>message</c> event; returns the check started for mail to a session here that can be woken, or to an alias
    /// (whose holder is looked up when the check runs), or null for other mail.
    /// </summary>
    public Task? Observe(HubMessage message, CancellationToken cancellationToken)
    {
        if (HarnessSessions.TargetOf(message.To, _machine) is { } target)
        {
            return CheckLaterAsync(message, target, cancellationToken);
        }

        // No slash: an alias or a PC's name. Mail to this PC as a whole has no one session to wake.
        var named = !message.To.Contains('/') && !string.Equals(message.To, _machine, StringComparison.OrdinalIgnoreCase);
        return named ? CheckLaterAsync(message, null, cancellationToken) : null;
    }

    /// <param name="known">The session the mail is addressed to by key; null when it is addressed to an alias.</param>
    private async Task CheckLaterAsync(HubMessage message, WakeTarget? known, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(Grace, _time, cancellationToken).ConfigureAwait(false);

            if ((known ?? await HolderAsync(message.To, cancellationToken).ConfigureAwait(false)) is not { } target)
            {
                // The alias is held by a session on another PC, by nothing that can be woken, or by nobody.
                return;
            }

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
                _log($"Unread mail {message.Id} for {message.To}: nothing can wake it (no session holds {alias}, no direct wake)");
                return;
            }

            if (!Admit(target.PushId))
            {
                // Past the cooldown or the hourly cap, the hub's 30-minute reminder is the net.
                _log($"Unread mail {message.Id} for {message.To}: not woken, {target.PushId} was woken less than {Cooldown.TotalMinutes:0} minutes ago or the hourly limit is reached");
                return;
            }

            if (direct)
            {
                var woken = await _direct!.WakeAsync(target, cancellationToken).ConfigureAwait(false);
                _log($"Unread mail {message.Id} for {message.To}: direct wake of {target.PushId} {(woken ? "worked" : "failed (the session may be open in its app)")}");
                if (woken)
                {
                    return;
                }
            }

            if (sitter is null || HarnessSessions.TargetOf(sitter.Key, _machine)?.PushId == target.PushId)
            {
                // No babysitter to fall back to, or it is the session itself: it can't wake itself.
                _log($"Unread mail {message.Id} for {message.To}: no babysitter to push {target.PushId} through");
                return;
            }

            await _host.SendMessageAsync(
                alias,
                $"{Verb} {target.PushId}\n{unread.Count} unread agent mail for this session, the oldest unread for {Grace.TotalMinutes:0} minutes or more. Sent by the Attention host on {_machine}.",
                cancellationToken).ConfigureAwait(false);
            _log($"Unread mail {message.Id} for {message.To}: pushed {target.PushId} through {alias}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (HubException ex)
        {
            // Tolerable: the push is a second net; the mail stays in the inbox, and the hub's 30-minute reminder still comes.
            Trace.TraceWarning($"Mail push check failed for {message.Id}: {ex}");
            _log($"Unread mail {message.Id} for {message.To}: the check failed: {ex.Message}");
        }
    }

    /// <summary>The session on this PC that holds <paramref name="alias"/>, if it is one that can be woken.</summary>
    private async Task<WakeTarget?> HolderAsync(string alias, CancellationToken cancellationToken)
    {
        var agents = await _host.AgentsAsync(cancellationToken).ConfigureAwait(false);
        var holder = agents.FirstOrDefault(a => string.Equals(a.Alias, alias, StringComparison.OrdinalIgnoreCase));
        return holder is null ? null : HarnessSessions.TargetOf(holder.Key, _machine);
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

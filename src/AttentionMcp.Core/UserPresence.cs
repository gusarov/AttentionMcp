namespace AttentionMcp.Core;

/// <summary>Whether the user can be interrupted at this PC.</summary>
public enum UserPresence
{
    /// <summary>Input within <see cref="PresenceMonitor.IdleAfter"/>, nothing full-screen.</summary>
    Active,

    /// <summary>No input for <see cref="PresenceMonitor.IdleAfter"/>; popups still show and wait on screen.</summary>
    Idle,

    /// <summary>Presenting, a full-screen app, or Windows Focus / Do not disturb: popups are held.</summary>
    Busy,

    /// <summary>The session is locked or switched away: popups are held.</summary>
    Locked,
}

public static class UserPresenceExtensions
{
    /// <summary>Busy and locked hold new popups and hide visible ones until the user is back.</summary>
    public static bool HoldsPopups(this UserPresence presence) => presence is UserPresence.Busy or UserPresence.Locked;

    /// <summary>The state reported to the hub: active, busy or away.</summary>
    public static string HubState(this UserPresence presence) => presence switch
    {
        UserPresence.Active => "active",
        UserPresence.Busy => "busy",
        _ => "away",
    };
}

/// <summary>
/// Polls the presence signals every <see cref="CheckInterval"/> and raises <see cref="Changed"/> on each transition.
/// Locked wins over busy, and busy over idle.
/// </summary>
public sealed class PresenceMonitor
{
    public static readonly TimeSpan IdleAfter = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(2);

    private readonly Func<TimeSpan> _idle;
    private readonly Func<bool> _busy;
    private readonly Func<bool> _locked;
    private readonly TimeProvider _time;

    /// <param name="idle">Time since the last keyboard or mouse input.</param>
    /// <param name="busy">Presenting, full screen, or Focus / Do not disturb.</param>
    /// <param name="locked">The session is locked or not the active one.</param>
    public PresenceMonitor(Func<TimeSpan> idle, Func<bool> busy, Func<bool> locked, TimeProvider time)
    {
        _idle = idle;
        _busy = busy;
        _locked = locked;
        _time = time;
        Current = Evaluate();
    }

    public UserPresence Current { get; private set; }

    /// <summary>Raised on the polling thread with the new state.</summary>
    public event EventHandler<UserPresence>? Changed;

    /// <summary>One check; returns the current state.</summary>
    public UserPresence Check()
    {
        var next = Evaluate();
        if (next != Current)
        {
            Current = next;
            Changed?.Invoke(this, next);
        }

        return next;
    }

    /// <summary>Checks every <see cref="CheckInterval"/> until cancelled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(CheckInterval, _time);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                Check();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    private UserPresence Evaluate() =>
        _locked() ? UserPresence.Locked
        : _busy() ? UserPresence.Busy
        : _idle() >= IdleAfter ? UserPresence.Idle
        : UserPresence.Active;
}

using System.Diagnostics;

namespace AttentionMcp.Core.Hub;

/// <summary>
/// Reports to the hub whether the user is at this PC and can be interrupted (active, busy or away), so it can tell where to reach
/// them. Checked every <see cref="CheckInterval"/>: a change is posted at once; an unchanged active or busy state is repeated at most
/// once per <see cref="MinInterval"/>, and away is posted once. Only the machine name and the state are sent.
/// </summary>
public sealed class HubPresence
{
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(60);

    private readonly HubClient _client;
    private readonly Func<UserPresence> _presence;
    private readonly TimeProvider _time;
    private DateTimeOffset? _lastPost;
    private string? _lastState;

    public HubPresence(HubClient client, Func<UserPresence> presence, TimeProvider time)
    {
        _client = client;
        _presence = presence;
        _time = time;
    }

    /// <summary>One check; returns whether presence was posted.</summary>
    public async Task<bool> CheckAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var state = _presence().HubState();
        var changed = state != _lastState;
        var due = _lastPost is not { } last || now - last >= MinInterval;
        var post = changed
            // At startup an away PC says nothing, as before: the hub already treats a silent PC as away.
            ? _lastState is not null || state != "away"
            : state != "away" && due;
        _lastState = state;
        if (!post)
        {
            return false;
        }

        // Counted even if the post fails, so an unreachable hub isn't hit on every check.
        _lastPost = now;
        try
        {
            await _client.PostPresenceAsync(state, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (HubException ex)
        {
            // Tolerable: presence is a hint; active and busy are repeated within a minute, and a silent PC reads as away.
            Trace.TraceWarning($"Hub presence failed: {ex}");
            return false;
        }
    }

    /// <summary>Checks every <see cref="CheckInterval"/> until cancelled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(CheckInterval, _time);
        try
        {
            do
            {
                await CheckAsync(cancellationToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }
}

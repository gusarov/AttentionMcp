using System.Diagnostics;

namespace AttentionMcp.Core.Hub;

/// <summary>
/// Reports to the hub that someone is using this PC, so it can tell where the user is: checked every
/// <see cref="CheckInterval"/>, posted only while the last input is under <see cref="ActiveWithin"/> old, and at most once per
/// <see cref="MinInterval"/>. Only the machine name is sent.
/// </summary>
public sealed class HubPresence
{
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan ActiveWithin = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(60);

    private readonly HubClient _client;
    private readonly Func<TimeSpan> _idle;
    private readonly TimeProvider _time;
    private DateTimeOffset? _lastPost;

    /// <param name="idle">Time since the user's last keyboard or mouse input on this PC.</param>
    public HubPresence(HubClient client, Func<TimeSpan> idle, TimeProvider time)
    {
        _client = client;
        _idle = idle;
        _time = time;
    }

    /// <summary>One check; returns whether presence was posted.</summary>
    public async Task<bool> CheckAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (_idle() >= ActiveWithin || (_lastPost is { } last && now - last < MinInterval))
        {
            return false;
        }

        // Counted even if the post fails, so an unreachable hub isn't hit on every check.
        _lastPost = now;
        try
        {
            await _client.PostPresenceAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (HubException ex)
        {
            // Tolerable: presence is a hint; the next active minute tries again.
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

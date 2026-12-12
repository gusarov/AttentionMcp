namespace AttentionMcp.Core.Hub;

/// <summary>
/// The host's side of <c>wait-mail</c>: the host already holds this PC's one hub stream, so local waiters block here instead of
/// each holding a long-poll on the hub. A <c>message</c> event only wakes waiters; they then read their own inbox (peek, print,
/// ack), so delivery never depends on this relay.
/// </summary>
public sealed class AgentMailRelay
{
    /// <summary>How long a message is remembered for a waiter that registers just after it arrived.</summary>
    public static readonly TimeSpan Memory = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly List<(DateTimeOffset At, string To)> _recent = [];
    private readonly List<Waiter> _waiters = [];
    private readonly TimeProvider _time;
    private volatile bool _connected;

    public AgentMailRelay(TimeProvider time) => _time = time;

    /// <summary>Whether the hub stream is up; while it isn't, waiters are told to poll the hub themselves.</summary>
    public bool Connected => _connected;

    /// <summary>
    /// The stream went up or down. Going down wakes every waiter, so it re-reads its inbox and, finding the relay gone, falls
    /// back to the hub.
    /// </summary>
    public void SetConnected(bool connected)
    {
        _connected = connected;
        if (!connected)
        {
            Wake(_ => true);
        }
    }

    /// <summary>A <c>message</c> event: wakes the waiters it may be for.</summary>
    public void Publish(HubMessage message)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            _recent.RemoveAll(r => now - r.At > Memory);
            _recent.Add((now, message.To));
        }

        Wake(key => Matches(key, message.To));
    }

    /// <summary>
    /// Waits for mail that may be for <paramref name="agentKey"/>: true when some arrived (at or after <paramref name="since"/>,
    /// which covers mail that came while the caller was reading its inbox), false on timeout or when the stream dropped.
    /// </summary>
    public async Task<bool> WaitAsync(string agentKey, DateTimeOffset since, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var waiter = new Waiter(agentKey);
        lock (_gate)
        {
            if (_recent.Any(r => r.At >= since && Matches(agentKey, r.To)))
            {
                return true;
            }

            _waiters.Add(waiter);
        }

        try
        {
            return await waiter.Signal.Task.WaitAsync(timeout, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
        finally
        {
            lock (_gate)
            {
                _waiters.Remove(waiter);
            }
        }
    }

    /// <summary>
    /// Mail for this key, or for an alias or a machine name (no slash), which can't be resolved locally: waking a waiter it
    /// isn't for only costs one inbox read.
    /// </summary>
    public static bool Matches(string agentKey, string to) =>
        string.Equals(agentKey, to, StringComparison.OrdinalIgnoreCase) || !to.Contains('/');

    private void Wake(Func<string, bool> match)
    {
        List<Waiter> woken;
        lock (_gate)
        {
            woken = _waiters.Where(w => match(w.Key)).ToList();
        }

        foreach (var waiter in woken)
        {
            waiter.Signal.TrySetResult(_connected);
        }
    }

    /// <summary>A class, not a record: two waiters with the same key must stay distinct in the list.</summary>
    private sealed class Waiter(string key)
    {
        public string Key { get; } = key;

        public TaskCompletionSource<bool> Signal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

namespace AttentionMcp.Core;

public sealed class LoopGuardSettings
{
    public bool Enabled { get; set; } = true;

    public int NotifyPerMinute { get; set; } = 5;

    public int NotifyPerHour { get; set; } = 30;

    /// <summary>Soft limit: exceeding it rejects the call immediately but does not count as a loop.</summary>
    public int MaxPendingAsks { get; set; } = 2;

    public int AsksPerTenMinutes { get; set; } = 5;

    public int AttractPerTenMinutes { get; set; } = 1;

    /// <summary>Questions the user dismissed in a row before the session is treated as misbehaving.</summary>
    public int DismissStreak { get; set; } = 3;

    public int FirstMuteMinutes { get; set; } = 15;

    public int RepeatMuteMinutes { get; set; } = 60;

    /// <summary>Trips that mute; the next one blocks the session until it restarts.</summary>
    public int MutesBeforeBlock { get; set; } = 2;

    /// <summary>How long a call from a muted or blocked session is held before failing; this slows the agent's loop.</summary>
    public int HoldSeconds { get; set; } = 300;

    /// <summary>Limits are lifted for this long after the user releases a session.</summary>
    public int ReleaseMinutes { get; set; } = 10;
}

public sealed record GuardVerdict(bool Allowed, string? Error = null)
{
    public static readonly GuardVerdict Allow = new(true);
}

/// <summary>
/// Per-session rate limiting of attention requests. Tripping a limit mutes the session (escalating to a block),
/// raises a single system alert and holds the session's further calls so a runaway agent loop is slowed down,
/// until the user releases it or the hold expires with a rate_limited error.
/// </summary>
public sealed class LoopGuard : IDisposable
{
    public const string ReleaseChoice = "Release";
    public const string BlockChoice = "Block session";
    public const string ErrorPrefix = "rate_limited: ";

    private readonly AttentionRequestStore _store;
    private readonly TimeProvider _time;
    private readonly Func<LoopGuardSettings> _settings;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _alertSessions = new(StringComparer.Ordinal);
    private volatile bool _disposed;

    public LoopGuard(AttentionRequestStore store, TimeProvider time, Func<LoopGuardSettings> settings)
    {
        _store = store;
        _time = time;
        _settings = settings;
        _store.Resolved += OnResolved;
    }

    public event EventHandler? Changed;

    private enum CallKind
    {
        Notify,
        Ask,
        Attract,
    }

    public int HeldCalls
    {
        get
        {
            lock (_gate)
            {
                return _sessions.Values.Sum(s => s.Held);
            }
        }
    }

    /// <summary>Requests from servers that predate session keys fall back to their source label.</summary>
    public static string SessionOf(AttentionRequest request) =>
        string.IsNullOrEmpty(request.Session) ? $"source: {request.Source}" : request.Session;

    /// <summary>
    /// Admits the request, rejects it, or (for a misbehaving session) holds it until released or the hold expires.
    /// </summary>
    public async Task<GuardVerdict> CheckAsync(AttentionRequest request, CancellationToken cancellationToken)
    {
        var verdict = Decide(request, mayHold: true, out var hold);
        if (hold is null)
        {
            return verdict;
        }

        try
        {
            await hold.Signal.WaitAsync(hold.Duration, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        finally
        {
            lock (_gate)
            {
                hold.State.Held--;
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }

        return Decide(request, mayHold: false, out _);
    }

    /// <summary>Lifts every mute and block and lets all held calls through.</summary>
    public void ReleaseAll()
    {
        List<string> alerts;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            foreach (var state in _sessions.Values.Where(s => s.Blocked || s.MutedUntil > now || s.Held > 0))
            {
                Release(state, now);
            }

            alerts = [.. _alertSessions.Keys];
        }

        foreach (var id in alerts)
        {
            _store.TryResolve(id, AttentionStatus.Cancelled, null, "Released from the tray.", "host");
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _store.Resolved -= OnResolved;
        lock (_gate)
        {
            _disposed = true;
            foreach (var state in _sessions.Values)
            {
                // Wakes held calls; Decide rejects them because the guard is shutting down.
                state.ReleaseSignal.TrySetResult();
            }
        }
    }

    private GuardVerdict Decide(AttentionRequest request, bool mayHold, out Hold? hold)
    {
        hold = null;
        if (_disposed)
        {
            return new GuardVerdict(false, "The attention host is shutting down.");
        }
        var settings = _settings();
        if (!settings.Enabled || request.IsSystem || request.FromHarness)
        {
            return GuardVerdict.Allow;
        }

        var key = SessionOf(request);
        var kind = Classify(request);
        var pendingAsks = kind == CallKind.Ask ? PendingAsks(key).Count : 0;
        Trip trip;
        GuardVerdict verdict;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var state = GetState(key);
            state.LastSource = request.Source;
            state.Prune(now);

            if (state.ExemptUntil > now)
            {
                state.Record(kind, request.Title, now);
                return GuardVerdict.Allow;
            }

            if (Restriction(state, now) is { } restricted)
            {
                hold = mayHold ? HoldFor(state, now, settings) : null;
                return restricted;
            }

            if (kind == CallKind.Ask && pendingAsks >= settings.MaxPendingAsks)
            {
                return new GuardVerdict(false,
                    $"{ErrorPrefix}this session already has {pendingAsks} unanswered questions (limit {settings.MaxPendingAsks}). " +
                    "Wait for an answer with get_response or withdraw one with cancel_request before asking again.");
            }

            var reason = Evaluate(state, kind, now, settings);
            state.Record(kind, request.Title, now);
            if (reason is null)
            {
                return GuardVerdict.Allow;
            }

            trip = BeginTrip(key, state, reason, now, settings);
            verdict = Restriction(state, now)!;
            hold = mayHold ? HoldFor(state, now, settings) : null;
        }

        Apply(trip);
        return verdict;
    }

    private static Hold HoldFor(SessionState state, DateTimeOffset now, LoopGuardSettings settings)
    {
        var duration = TimeSpan.FromSeconds(settings.HoldSeconds);
        if (!state.Blocked && state.MutedUntil - now < duration)
        {
            duration = state.MutedUntil - now;
        }

        state.Held++;
        return new Hold(state, state.ReleaseSignal.Task, duration < TimeSpan.Zero ? TimeSpan.Zero : duration);
    }

    private void Release(SessionState state, DateTimeOffset now)
    {
        state.Blocked = false;
        state.MutedUntil = DateTimeOffset.MinValue;
        state.ExemptUntil = now.AddMinutes(_settings().ReleaseMinutes);
        state.DismissStreak = 0;
        state.ReleaseSignal.TrySetResult();
        state.ReleaseSignal = NewSignal();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static CallKind Classify(AttentionRequest request) => request switch
    {
        { Kind: AttentionKind.Notify } => CallKind.Notify,
        { Persistent: true } => CallKind.Attract,
        _ => CallKind.Ask,
    };

    private static string? Evaluate(SessionState state, CallKind kind, DateTimeOffset now, LoopGuardSettings c)
    {
        var calls = state.CallsOf(kind);
        int Within(TimeSpan window) => calls.Count(t => now - t < window);

        return kind switch
        {
            CallKind.Notify when Within(TimeSpan.FromMinutes(1)) >= c.NotifyPerMinute =>
                $"more than {c.NotifyPerMinute} notifications within a minute",
            CallKind.Notify when Within(TimeSpan.FromHours(1)) >= c.NotifyPerHour =>
                $"more than {c.NotifyPerHour} notifications within an hour",
            CallKind.Ask when Within(TimeSpan.FromMinutes(10)) >= c.AsksPerTenMinutes =>
                $"more than {c.AsksPerTenMinutes} questions within 10 minutes",
            CallKind.Attract when Within(TimeSpan.FromMinutes(10)) >= c.AttractPerTenMinutes =>
                $"more than {c.AttractPerTenMinutes} attention alarm(s) within 10 minutes",
            _ => null,
        };
    }

    private static GuardVerdict? Restriction(SessionState state, DateTimeOffset now)
    {
        if (state.Blocked)
        {
            return new GuardVerdict(false,
                $"{ErrorPrefix}the loop guard blocked this session's attention calls until the session restarts ({state.Reason}). " +
                "Stop calling attention tools and report to the user in chat instead.");
        }

        if (state.MutedUntil > now)
        {
            return new GuardVerdict(false,
                $"{ErrorPrefix}the loop guard muted this session's attention calls until {state.MutedUntil.ToLocalTime():HH:mm} ({state.Reason}). " +
                "Stop calling attention tools and report to the user in chat instead.");
        }

        return null;
    }

    private Trip BeginTrip(string key, SessionState state, string reason, DateTimeOffset now, LoopGuardSettings settings)
    {
        state.Strikes++;
        state.Reason = reason;
        state.DismissStreak = 0;
        var blocked = state.Strikes > settings.MutesBeforeBlock;
        var muteMinutes = state.Strikes == 1 ? settings.FirstMuteMinutes : settings.RepeatMuteMinutes;
        if (blocked)
        {
            state.Blocked = true;
        }
        else
        {
            state.MutedUntil = now.AddMinutes(muteMinutes);
        }

        var stale = state.AlertId;
        var id = "guard-" + Guid.NewGuid().ToString("N")[..8];
        state.AlertId = id;
        _alertSessions[id] = key;

        var keep = blocked ? "Keep blocked" : $"Keep muted {muteMinutes} min";
        var reasons = new Dictionary<string, string>
        {
            [keep] = "keep slowing it down",
            [ReleaseChoice] = $"it was legitimate: let held calls through, no limits for {settings.ReleaseMinutes} min",
        };
        if (!blocked)
        {
            reasons[BlockChoice] = "hold its calls until the session restarts";
        }

        var recent = string.Join("\n", state.Recent.Reverse().Select(c =>
            $"- `{c.At.ToLocalTime():HH:mm:ss}` {c.Kind.ToString().ToLowerInvariant()}: {c.Title}"));
        var effect = blocked
            ? "Its attention calls are **blocked** until the session restarts"
            : $"Its attention calls are **muted for {muteMinutes} min**";

        var alert = new AttentionRequest
        {
            Id = id,
            Kind = AttentionKind.Ask,
            IsSystem = true,
            Level = AttentionLevel.Urgent,
            Source = "Loop guard",
            Session = key,
            Title = blocked ? "Loop guard: session blocked" : "Loop guard: session muted",
            Message =
                $"**{state.LastSource}** looks stuck in a loop: {reason}.\n\n" +
                $"{effect}. Each new call is **held for up to {settings.HoldSeconds / 60.0:0.#} min** to slow the agent down, " +
                "then fails telling it to stop and report in chat.\n\n" +
                $"Recent calls:\n{recent}\n\n" +
                $"Strike {state.Strikes} · `{key}`",
            Options = [.. reasons.Keys],
            Recommended = [keep],
            OptionReasons = reasons,
        };

        return new Trip(key, alert, stale, blocked);
    }

    private void Apply(Trip trip)
    {
        if (trip.StaleAlertId is { } stale)
        {
            _store.TryResolve(stale, AttentionStatus.Cancelled, null, "Superseded by a newer loop guard alert.", "host");
        }

        _store.Submit(trip.Alert);
        if (trip.Blocked)
        {
            CancelPendingAsks(trip.Session);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnResolved(object? sender, AttentionRecord record)
    {
        if (record.Request.IsSystem)
        {
            OnAlertResolved(record);
            return;
        }

        var settings = _settings();
        if (!settings.Enabled || record.Request.Kind != AttentionKind.Ask || record.Request.Persistent)
        {
            return;
        }

        Trip? trip = null;
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var key = SessionOf(record.Request);
            var state = GetState(key);
            if (record.Response.Status == AttentionStatus.Answered)
            {
                state.DismissStreak = 0;
            }
            else if (record.Response is { Status: AttentionStatus.Dismissed, Channel: "popup" }
                && ++state.DismissStreak >= settings.DismissStreak
                && state.ExemptUntil <= now
                && Restriction(state, now) is null)
            {
                trip = BeginTrip(key, state, $"you dismissed {settings.DismissStreak} of its questions in a row", now, settings);
            }
        }

        if (trip is not null)
        {
            Apply(trip);
        }
    }

    private void OnAlertResolved(AttentionRecord record)
    {
        string? blockSession = null;
        lock (_gate)
        {
            if (!_alertSessions.Remove(record.Request.Id, out var session))
            {
                return;
            }

            var state = GetState(session);
            if (state.AlertId == record.Request.Id)
            {
                state.AlertId = null;
            }

            if (record.Response.Choice == ReleaseChoice)
            {
                Release(state, _time.GetUtcNow());
            }
            else if (record.Response.Choice == BlockChoice)
            {
                state.Blocked = true;
                blockSession = session;
            }
        }

        if (blockSession is not null)
        {
            CancelPendingAsks(blockSession);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private List<AttentionRecord> PendingAsks(string session) =>
        _store.List(pendingOnly: true)
            .Where(r => r.Request is { Kind: AttentionKind.Ask, IsSystem: false } && SessionOf(r.Request) == session)
            .ToList();

    private void CancelPendingAsks(string session)
    {
        foreach (var record in PendingAsks(session))
        {
            _store.TryResolve(record.Request.Id, AttentionStatus.Cancelled, null, "Blocked by the loop guard.", "host");
        }
    }

    private SessionState GetState(string key)
    {
        if (!_sessions.TryGetValue(key, out var state))
        {
            _sessions[key] = state = new SessionState();
        }

        return state;
    }

    private sealed record Hold(SessionState State, Task Signal, TimeSpan Duration);

    private sealed record Trip(string Session, AttentionRequest Alert, string? StaleAlertId, bool Blocked);

    private sealed record RecentCall(DateTimeOffset At, CallKind Kind, string Title);

    private sealed class SessionState
    {
        private readonly List<DateTimeOffset> _notifies = [];
        private readonly List<DateTimeOffset> _asks = [];
        private readonly List<DateTimeOffset> _attracts = [];

        public Queue<RecentCall> Recent { get; } = new();

        public TaskCompletionSource ReleaseSignal { get; set; } = NewSignal();

        public int Held { get; set; }

        public string LastSource { get; set; } = "";

        public string Reason { get; set; } = "";

        public int Strikes { get; set; }

        public int DismissStreak { get; set; }

        public bool Blocked { get; set; }

        public DateTimeOffset MutedUntil { get; set; } = DateTimeOffset.MinValue;

        public DateTimeOffset ExemptUntil { get; set; } = DateTimeOffset.MinValue;

        public string? AlertId { get; set; }

        public List<DateTimeOffset> CallsOf(CallKind kind) => kind switch
        {
            CallKind.Notify => _notifies,
            CallKind.Ask => _asks,
            _ => _attracts,
        };

        public void Record(CallKind kind, string title, DateTimeOffset now)
        {
            CallsOf(kind).Add(now);
            Recent.Enqueue(new RecentCall(now, kind, title));
            while (Recent.Count > 6)
            {
                Recent.Dequeue();
            }
        }

        public void Prune(DateTimeOffset now)
        {
            foreach (var calls in new[] { _notifies, _asks, _attracts })
            {
                calls.RemoveAll(t => now - t > TimeSpan.FromHours(1));
            }
        }
    }
}

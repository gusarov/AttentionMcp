namespace AttentionMcp.Core;

/// <summary>
/// Owns the lifecycle of every attention request: submission, timeout, resolution and history.
/// Thread-safe; events are raised outside the lock on the calling thread.
/// </summary>
public sealed class AttentionRequestStore : IDisposable
{
    /// <summary>30 days; longer timeouts exceed what timers support.</summary>
    public const int MaxTimeoutSeconds = 30 * 24 * 60 * 60;

    /// <summary>With no earlier turn end on record (first turn, or the host restarted), how far back an agent's notification counts.</summary>
    public static readonly TimeSpan FirstTurnLookback = TimeSpan.FromMinutes(30);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];

    // Hub items that were still pending when the host last stopped; the hub's snapshot brings them back.
    private readonly HashSet<string> _pendingBeforeRestart = new(StringComparer.Ordinal);

    /// <summary>When the last request with each <see cref="AttentionRequest.ReplaceKey"/> arrived, shown or skipped.</summary>
    private readonly Dictionary<string, DateTimeOffset> _turnEnds = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly int _historyLimit;
    private readonly Func<bool> _automaticNotices;

    /// <param name="automaticNotices">Whether <see cref="AttentionRequest.Automatic"/> notices are shown; they are skipped when it returns false.</param>
    public AttentionRequestStore(TimeProvider time, int historyLimit = 500, Func<bool>? automaticNotices = null)
    {
        _time = time;
        _historyLimit = historyLimit;
        _automaticNotices = automaticNotices ?? (() => true);
    }

    public event EventHandler<AttentionRecord>? Submitted;

    public event EventHandler<AttentionRecord>? Resolved;

    public event EventHandler? Changed;

    /// <summary>
    /// Someone answered a <see cref="AttentionRequest.Remote"/> request on this PC. The request stays pending until the hub
    /// closes it (<see cref="ResolveRemote"/>), since another surface may have answered first.
    /// </summary>
    public event EventHandler<RemoteAnswer>? RemoteAnswered;

    /// <summary>Channels a person answers on here; only these are forwarded to the hub.</summary>
    public static readonly IReadOnlySet<string> LocalSurfaces = new HashSet<string>(StringComparer.Ordinal) { "popup", "toast", "tray" };

    public int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Values.Count(e => e.Response.Status == AttentionStatus.Pending);
            }
        }
    }

    public AttentionRecord Submit(AttentionRequest request)
    {
        var now = _time.GetUtcNow();
        var normalized = request with
        {
            Id = string.IsNullOrWhiteSpace(request.Id) ? Guid.NewGuid().ToString("N")[..12] : request.Id,
            CreatedAt = request.Remote && request.CreatedAt != default ? request.CreatedAt : now,
            TimeoutSeconds = Math.Clamp(request.TimeoutSeconds, 0, MaxTimeoutSeconds),
        };
        var entry = new Entry(normalized);

        AttentionRecord record;
        var replaced = new List<Entry>();
        lock (_gate)
        {
            if (_entries.ContainsKey(normalized.Id))
            {
                throw new InvalidOperationException($"Request '{normalized.Id}' already exists.");
            }

            if (!string.IsNullOrEmpty(normalized.ReplaceKey))
            {
                foreach (var id in _order.Where(id => _entries[id].Request.ReplaceKey == normalized.ReplaceKey).ToList())
                {
                    replaced.Add(_entries[id]);
                    _entries.Remove(id);
                    _order.Remove(id);
                }
            }

            var skipReason = normalized.Automatic && !_automaticNotices()
                ? "Skipped: automatic notices are turned off."
                : AgentAlreadyNotified(normalized, now) ? "Skipped: the agent already sent its own notification this turn." : null;
            if (skipReason is not null)
            {
                entry.Response = entry.Response with
                {
                    Status = AttentionStatus.Cancelled,
                    Text = skipReason,
                    Channel = "skipped",
                    RespondedAt = now,
                };
                record = entry.ToRecord();
            }
            else
            {
                _entries.Add(normalized.Id, entry);
                _order.Add(normalized.Id);
                TrimHistory();
                record = entry.ToRecord();
            }
        }

        foreach (var old in replaced)
        {
            Retire(old, normalized.Id);
        }

        if (record.Response.Status != AttentionStatus.Pending)
        {
            entry.Completion.TrySetResult(record.Response);
            Changed?.Invoke(this, EventArgs.Empty);
            return record;
        }

        if (normalized.TimeoutSeconds > 0 && !normalized.Remote)
        {
            entry.Timer = _time.CreateTimer(
                _ => TryResolve(normalized.Id, AttentionStatus.TimedOut, normalized.DefaultOption, null, "timeout"),
                null,
                TimeSpan.FromSeconds(normalized.TimeoutSeconds),
                Timeout.InfiniteTimeSpan);
        }

        Submitted?.Invoke(this, record);
        Changed?.Invoke(this, EventArgs.Empty);
        return record;
    }

    /// <summary>
    /// Resolves a local request. For a <see cref="AttentionRequest.Remote"/> one, an answer from a local surface is raised as
    /// <see cref="RemoteAnswered"/> instead (dismissing an ask only hides it here); other channels leave it alone.
    /// </summary>
    public bool TryResolve(string id, AttentionStatus status, string? choice, string? text, string channel)
    {
        if (status == AttentionStatus.Pending)
        {
            throw new ArgumentException("Cannot resolve a request to Pending.", nameof(status));
        }

        AttentionRecord? remote;
        lock (_gate)
        {
            remote = _entries.TryGetValue(id, out var found) && found.Request.Remote ? found.ToRecord() : null;
        }

        if (remote is not null)
        {
            if (remote.Response.Status != AttentionStatus.Pending || !LocalSurfaces.Contains(channel))
            {
                return false;
            }

            // Closing an ask's popup here must not take the question away from the other surfaces.
            if (!(status == AttentionStatus.Dismissed && remote.Request.Kind == AttentionKind.Ask))
            {
                RemoteAnswered?.Invoke(this, new RemoteAnswer(remote, status, choice, text, channel));
            }

            return true;
        }

        return Resolve(id, status, choice, text, channel);
    }

    /// <summary>Applies the hub's outcome to a mirrored request.</summary>
    public bool ResolveRemote(string id, AttentionStatus status, string? choice, string? text, string channel) =>
        status != AttentionStatus.Pending && Resolve(id, status, choice, text, channel);

    private bool Resolve(string id, AttentionStatus status, string? choice, string? text, string channel)
    {
        Entry? entry;
        AttentionRecord record;
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out entry) || entry.Response.Status != AttentionStatus.Pending)
            {
                return false;
            }

            entry.Response = entry.Response with
            {
                Status = status,
                Choice = choice,
                Text = text,
                Channel = channel,
                RespondedAt = _time.GetUtcNow(),
            };
            record = entry.ToRecord();
        }

        entry.Timer?.Dispose();
        entry.Completion.TrySetResult(record.Response);
        Resolved?.Invoke(this, record);
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// Waits up to <paramref name="maxWait"/> for the request to be resolved.
    /// Returns the current response (possibly still pending), or null when the id is unknown.
    /// </summary>
    public async Task<AttentionResponse?> WaitAsync(string id, TimeSpan maxWait, CancellationToken cancellationToken)
    {
        Entry? entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(id, out entry))
            {
                return null;
            }
        }

        if (maxWait > TimeSpan.Zero && !entry.Completion.Task.IsCompleted)
        {
            try
            {
                await entry.Completion.Task.WaitAsync(maxWait, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }
        }

        lock (_gate)
        {
            return entry.Response;
        }
    }

    public AttentionRecord? Get(string id)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(id, out var entry) ? entry.ToRecord() : null;
        }
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<AttentionRecord> List(bool pendingOnly = false)
    {
        lock (_gate)
        {
            return _order
                .Select(id => _entries[id])
                .Where(e => !pendingOnly || e.Response.Status == AttentionStatus.Pending)
                .Select(e => e.ToRecord())
                .Reverse()
                .ToList();
        }
    }

    /// <summary>Whether this hub item was already pending, so already shown, before the host restarted.</summary>
    public bool WasPendingBeforeRestart(string requestId)
    {
        lock (_gate)
        {
            return _pendingBeforeRestart.Contains(requestId);
        }
    }

    /// <summary>Restores history from a previous run. Asks that were left pending can no longer be answered.</summary>
    public void Load(IEnumerable<AttentionRecord> records)
    {
        lock (_gate)
        {
            foreach (var record in records.OrderBy(r => r.Request.CreatedAt))
            {
                if (_entries.ContainsKey(record.Request.Id))
                {
                    continue;
                }

                var response = record.Response;

                // The hub's snapshot brings pending mirrored items back with their current state.
                if (response.Status == AttentionStatus.Pending && record.Request.Remote)
                {
                    _pendingBeforeRestart.Add(record.Request.Id);
                    continue;
                }

                if (response.Status == AttentionStatus.Pending && record.Request.Kind == AttentionKind.Ask)
                {
                    response = response with
                    {
                        Status = AttentionStatus.Cancelled,
                        Text = "Host restarted before an answer was given.",
                        Channel = "host",
                        RespondedAt = _time.GetUtcNow(),
                    };
                }

                var entry = new Entry(record.Request) { Response = response };
                if (response.Status != AttentionStatus.Pending)
                {
                    entry.Completion.TrySetResult(response);
                }

                _entries.Add(record.Request.Id, entry);
                _order.Add(record.Request.Id);
            }

            TrimHistory();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void ResolveAllPending(AttentionKind? kind, AttentionStatus status, string? text, string channel)
    {
        foreach (var record in List(pendingOnly: true).Where(r => kind is null || r.Request.Kind == kind))
        {
            TryResolve(record.Request.Id, status, null, text, channel);
        }
    }

    public void ClearResolved()
    {
        lock (_gate)
        {
            foreach (var id in _order.Where(id => _entries[id].Response.Status != AttentionStatus.Pending).ToList())
            {
                _entries.Remove(id);
                _order.Remove(id);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
            {
                entry.Timer?.Dispose();
            }
        }
    }

    /// <summary>
    /// For a <see cref="AttentionRequest.SkipIfAgentNotified"/> request: whether the same agent sent its own notification
    /// since the previous request with this key (the previous turn's end). Records this request as the new turn end.
    /// </summary>
    private bool AgentAlreadyNotified(AttentionRequest request, DateTimeOffset now)
    {
        if (!request.SkipIfAgentNotified || string.IsNullOrEmpty(request.ReplaceKey) || request.Origin is not { } origin)
        {
            return false;
        }

        var since = _turnEnds.TryGetValue(request.ReplaceKey, out var previous) ? previous : now - FirstTurnLookback;
        _turnEnds[request.ReplaceKey] = now;

        return _entries.Values.Any(e =>
            e.Request is { Kind: AttentionKind.Notify, FromHarness: false, IsSystem: false, Origin: { } other }
            && e.Request.CreatedAt > since
            && origin.SharesAgentWith(other));
    }

    /// <summary>Closes a request that a newer one with the same key replaced; its waiters see it cancelled.</summary>
    private void Retire(Entry old, string replacementId)
    {
        old.Timer?.Dispose();
        if (old.Response.Status != AttentionStatus.Pending)
        {
            return;
        }

        old.Response = old.Response with
        {
            Status = AttentionStatus.Cancelled,
            Text = $"Replaced by request '{replacementId}'.",
            Channel = "replaced",
            RespondedAt = _time.GetUtcNow(),
        };
        var record = old.ToRecord();
        old.Completion.TrySetResult(record.Response);
        Resolved?.Invoke(this, record);
    }

    private void TrimHistory()
    {
        var excess = _order.Count - _historyLimit;
        for (var i = 0; i < _order.Count && excess > 0;)
        {
            var id = _order[i];
            if (_entries[id].Response.Status == AttentionStatus.Pending)
            {
                i++;
                continue;
            }

            _entries.Remove(id);
            _order.RemoveAt(i);
            excess--;
        }
    }

    private sealed class Entry(AttentionRequest request)
    {
        public AttentionRequest Request { get; } = request;

        public AttentionResponse Response { get; set; } = new() { RequestId = request.Id, Status = AttentionStatus.Pending };

        public TaskCompletionSource<AttentionResponse> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ITimer? Timer { get; set; }

        public AttentionRecord ToRecord() => new(Request, Response);
    }
}

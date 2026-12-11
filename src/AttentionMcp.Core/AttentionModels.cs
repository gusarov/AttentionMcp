namespace AttentionMcp.Core;

public enum AttentionKind
{
    Notify,
    Ask,
}

public enum AttentionLevel
{
    Info,
    Success,
    Warning,
    Urgent,
}

public enum AttentionStatus
{
    Pending,
    Acknowledged,
    Answered,
    Dismissed,
    TimedOut,
    Cancelled,
}

public sealed record AttentionRequest
{
    public string Id { get; init; } = "";

    public AttentionKind Kind { get; init; }

    public string Title { get; init; } = "";

    public string Message { get; init; } = "";

    public AttentionLevel Level { get; init; } = AttentionLevel.Info;

    public IReadOnlyList<string> Options { get; init; } = [];

    /// <summary>Subset of <see cref="Options"/> the agent recommends; shown with a star and highlighted.</summary>
    public IReadOnlyList<string> Recommended { get; init; } = [];

    /// <summary>Short explanation per option, keyed by option text.</summary>
    public IReadOnlyDictionary<string, string> OptionReasons { get; init; } = new Dictionary<string, string>();

    public bool AllowFreeText { get; init; }

    public string? FreeTextPlaceholder { get; init; }

    /// <summary>Choice reported when the request times out.</summary>
    public string? DefaultOption { get; init; }

    /// <summary>Zero means the request never times out.</summary>
    public int TimeoutSeconds { get; init; }

    public string Source { get; init; } = "";

    /// <summary>Stable per-MCP-session key set by the server (not by the agent); used for rate limiting.</summary>
    public string Session { get; init; } = "";

    /// <summary>Raised by the host itself (loop guard); cannot be submitted, listed or cancelled by clients.</summary>
    public bool IsSystem { get; init; }

    /// <summary>
    /// Raised by an agent's harness on the user's behalf (e.g. a Claude Code permission prompt), not chosen by the model,
    /// so the loop guard neither counts nor holds it.
    /// </summary>
    public bool FromHarness { get; init; }

    /// <summary>
    /// A request with the same key replaces any earlier one: the earlier one leaves the screen and history,
    /// so at most one is kept per key and the new one starts its timers fresh.
    /// </summary>
    public string? ReplaceKey { get; init; }

    /// <summary>
    /// Dropped when the same agent sent its own notification since the previous request with this <see cref="ReplaceKey"/>,
    /// e.g. no generic "Claude finished" after the agent already said "deployed".
    /// </summary>
    public bool SkipIfAgentNotified { get; init; }

    /// <summary>
    /// Raised by a harness hook, not chosen by the model (permission popups, every turn's end); shown only while the host's
    /// "Claude Code hook popups" setting is on.
    /// </summary>
    public bool Automatic { get; init; }

    /// <summary>
    /// Mirrored from the Attention Hub: its id and creation time are the hub's, timeouts run on the hub, and an answer
    /// given here goes to the hub (<see cref="AttentionRequestStore.RemoteAnswered"/>) instead of resolving it locally.
    /// </summary>
    public bool Remote { get; init; }

    /// <summary>The agent and its process ancestry, so the user can jump back to the agent's window.</summary>
    public AttentionOrigin? Origin { get; init; }

    public bool Sound { get; init; } = true;

    public bool Popup { get; init; } = true;

    public bool Toast { get; init; } = true;

    /// <summary>Keeps re-playing sound and flashing until the user responds.</summary>
    public bool Persistent { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
}

public sealed record AttentionResponse
{
    public string RequestId { get; init; } = "";

    public AttentionStatus Status { get; init; }

    public string? Choice { get; init; }

    public string? Text { get; init; }

    /// <summary>Where the response came from: popup, toast, tray, timeout, agent, host.</summary>
    public string? Channel { get; init; }

    public DateTimeOffset? RespondedAt { get; init; }
}

public sealed record AttentionRecord(AttentionRequest Request, AttentionResponse Response);

/// <summary>A local answer to a hub-mirrored request, to be sent to the hub.</summary>
public sealed record RemoteAnswer(AttentionRecord Record, AttentionStatus Status, string? Choice, string? Text, string Channel);

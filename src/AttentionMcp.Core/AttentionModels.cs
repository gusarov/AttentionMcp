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

    public bool AllowFreeText { get; init; }

    public string? FreeTextPlaceholder { get; init; }

    /// <summary>Choice reported when the request times out.</summary>
    public string? DefaultOption { get; init; }

    /// <summary>Zero means the request never times out.</summary>
    public int TimeoutSeconds { get; init; }

    public string Source { get; init; } = "";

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

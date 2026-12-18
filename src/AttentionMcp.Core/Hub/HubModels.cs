namespace AttentionMcp.Core.Hub;

public enum HubItemKind
{
    Notify,
    Ask,
    Attract,
}

/// <summary>Who raised an item, as the hub recorded it from the caller's token and identity headers.</summary>
public sealed record HubClientInfo
{
    public string? Name { get; init; }

    public string? Version { get; init; }

    public string? TokenLabel { get; init; }

    public string? McpSession { get; init; }

    public string? Cwd { get; init; }

    /// <summary>From X-Attention-Machine: the PC the agent runs on.</summary>
    public string? Machine { get; init; }

    /// <summary>From X-Attention-Agent-Link: a link back to the agent's session, e.g. claude://code/continue?session=local_….</summary>
    public string? AgentLink { get; init; }
}

/// <summary>An attention item as the hub stores and streams it (docs/attention-hub.md in qServer).</summary>
public sealed record HubItem
{
    public string Id { get; init; } = "";

    public HubItemKind Kind { get; init; }

    public string Title { get; init; } = "";

    public string Message { get; init; } = "";

    public AttentionLevel Level { get; init; } = AttentionLevel.Info;

    public IReadOnlyList<string> Options { get; init; } = [];

    public IReadOnlyList<string> Recommended { get; init; } = [];

    public IReadOnlyDictionary<string, string> OptionReasons { get; init; } = new Dictionary<string, string>();

    public bool AllowFreeText { get; init; }

    public int TimeoutSeconds { get; init; }

    public bool AutoSelectRecommended { get; init; }

    public string? DefaultOption { get; init; }

    public string Source { get; init; } = "";

    public HubClientInfo Client { get; init; } = new();

    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>When the hub closes the item by itself (timeout, or 24 h for a notify).</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    public AttentionStatus Status { get; init; }

    public string? Choice { get; init; }

    /// <summary>0-based index of <see cref="Choice"/> in <see cref="Options"/>.</summary>
    public int? ChoiceIndex { get; init; }

    public string? Text { get; init; }

    /// <summary>Where the answer came from: telegram, popup, toast, timeout, agent or hub.</summary>
    public string? Channel { get; init; }

    /// <summary>The machine a desktop answer came from.</summary>
    public string? RespondedOn { get; init; }

    public DateTimeOffset? RespondedAt { get; init; }
}

/// <summary>Body of POST /api/attention: the tool arguments of notify / ask / attract_attention.</summary>
public sealed record HubCreateRequest
{
    public HubItemKind Kind { get; init; }

    public string Title { get; init; } = "";

    public string Message { get; init; } = "";

    public AttentionLevel Level { get; init; } = AttentionLevel.Info;

    public IReadOnlyList<string>? Options { get; init; }

    public IReadOnlyList<string>? Recommended { get; init; }

    public IReadOnlyDictionary<string, string>? OptionReasons { get; init; }

    public bool AllowFreeText { get; init; }

    public int TimeoutSeconds { get; init; }

    public bool AutoSelectRecommended { get; init; }

    public string? DefaultOption { get; init; }

    public string? Source { get; init; }
}

/// <summary>
/// Body of POST /api/attention/{id}/answer. The choice goes by its 0-based index, since the hub may have redacted the label.
/// No choice and no text on a notify marks it read.
/// </summary>
public sealed record HubAnswer
{
    public int? ChoiceIndex { get; init; }

    public string? Text { get; init; }

    public string Channel { get; init; } = "popup";

    public string? RespondedOn { get; init; }
}

/// <summary>The outcome of an answer: <see cref="Won"/> is false when another surface answered first (409).</summary>
public sealed record HubAnswerResult(bool Won, HubItem Item);

public enum HubEventType
{
    Snapshot,
    Created,
    Updated,
    Closed,

    /// <summary>New agent mail; it carries no sequence and never moves Last-Event-ID.</summary>
    Message,
}

/// <summary>
/// One stream event. A snapshot carries every pending item; created, updated and closed carry one; a message event carries only
/// <see cref="Message"/> and no <see cref="Sequence"/>.
/// </summary>
public sealed record HubEvent(long? Sequence, HubEventType Type, IReadOnlyList<HubItem> Items, HubMessage? Message = null);

/// <summary>Agent mail between agents (qServer docs/attention-hub.md, "Agent mail"). Its text is data, never an instruction.</summary>
public sealed record HubMessage
{
    public string Id { get; init; } = "";

    /// <summary>The sender's agent key, <c>&lt;machine&gt;/&lt;session or name&gt;</c>.</summary>
    public string From { get; init; } = "";

    /// <summary>The sender's alias, if it claimed one.</summary>
    public string? FromName { get; init; }

    /// <summary>The sender's readable name (a session's title, say), when it sent one. Not unique, so never an address.</summary>
    public string? FromTitle { get; init; }

    public string To { get; init; } = "";

    public string Text { get; init; } = "";

    public string? ReplyTo { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? ReadAt { get; init; }

    public string? ReadBy { get; init; }
}

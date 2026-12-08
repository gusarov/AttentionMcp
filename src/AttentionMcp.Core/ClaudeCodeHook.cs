using System.Text.Json;
using System.Text.Json.Nodes;

namespace AttentionMcp.Core;

/// <summary>
/// Translates Claude Code hook events (the JSON a hook receives on stdin) into attention requests,
/// and the user's answer to a permission popup back into the hook's JSON decision.
/// Supported events: Notification, Stop and PermissionRequest; others are ignored.
/// </summary>
public sealed class ClaudeCodeHook
{
    public const string AllowOption = "Allow";
    public const string AlwaysAllowOption = "Always allow";
    public const string DenyOption = "Deny";

    /// <summary>Stays under the hook's 600 s timeout so the popup closes before Claude Code gives up on the hook.</summary>
    public const int PermissionPopupSeconds = 570;

    private const int MaxDetailLength = 1200;
    private const int MaxSummaryLength = 600;

    /// <summary>Returns the request to show, or null when the event needs no attention.</summary>
    public AttentionRequest? CreateRequest(JsonElement input)
    {
        var folder = FolderName(Text(input, "cwd"));
        var source = string.IsNullOrEmpty(folder) ? "Claude Code" : $"Claude Code · {folder}";
        var sessionId = Text(input, "session_id") ?? "";
        var session = $"claude-code hooks · {folder} · {(sessionId.Length > 8 ? sessionId[..8] : sessionId)}";

        var eventName = Text(input, "hook_event_name");
        var request = eventName switch
        {
            "Notification" => FromNotification(input),
            "Stop" => FromStop(input),
            "PermissionRequest" => FromPermissionRequest(input),
            _ => null,
        };

        if (request is null)
        {
            return null;
        }

        // One "Claude finished" per session: a newer turn's replaces the last, so its auto-hide timer restarts.
        // It stays quiet when the agent already sent its own notification that turn.
        var stop = eventName == "Stop" && sessionId.Length > 0;
        return request with
        {
            Source = source,
            Session = session,
            FromHarness = true,
            ReplaceKey = stop ? $"claude-code-stop:{sessionId}" : null,
            SkipIfAgentNotified = stop,
            // Hook popups duplicate Claude Code's own prompts and aren't the model's choice, so they stay off unless enabled.
            Automatic = true,
        };
    }

    /// <summary>
    /// The hook's stdout for a permission popup's final response, or null to leave the decision to Claude Code's own dialog
    /// (dismissed, timed out, cancelled, or not a PermissionRequest).
    /// </summary>
    public string? CreateOutput(JsonElement input, AttentionResponse response)
    {
        if (Text(input, "hook_event_name") != "PermissionRequest" || response.Status != AttentionStatus.Answered)
        {
            return null;
        }

        var decision = new JsonObject();
        if (Is(response.Choice, AllowOption) || Is(response.Choice, AlwaysAllowOption))
        {
            decision["behavior"] = "allow";
            if (Is(response.Choice, AlwaysAllowOption) && Suggestions(input) is { } suggestions)
            {
                decision["updatedPermissions"] = JsonNode.Parse(suggestions.GetRawText());
            }
        }
        else if (Is(response.Choice, DenyOption) || (response.Choice is null && !string.IsNullOrWhiteSpace(response.Text)))
        {
            // A typed reply without a button reads as "no, do this instead".
            decision["behavior"] = "deny";
            decision["message"] = string.IsNullOrWhiteSpace(response.Text)
                ? "The user denied this from the desktop popup."
                : $"The user denied this from the desktop popup: {response.Text.Trim()}";
        }
        else
        {
            return null;
        }

        return new JsonObject
        {
            ["hookSpecificOutput"] = new JsonObject
            {
                ["hookEventName"] = "PermissionRequest",
                ["decision"] = decision,
            },
        }.ToJsonString();
    }

    private static AttentionRequest FromNotification(JsonElement input)
    {
        var type = Text(input, "notification_type");
        var (title, level) = type switch
        {
            "permission_prompt" => ("Claude needs your permission", AttentionLevel.Warning),
            "idle_prompt" => ("Claude is waiting for your input", AttentionLevel.Info),
            "elicitation_dialog" or "elicitation_url_dialog" => ("Claude needs your input", AttentionLevel.Warning),
            _ => ("Claude Code", AttentionLevel.Info),
        };

        return new AttentionRequest
        {
            Kind = AttentionKind.Notify,
            Title = Text(input, "title") is { Length: > 0 } custom ? custom : title,
            Message = Text(input, "message") ?? "",
            Level = level,
        };
    }

    private static AttentionRequest? FromStop(JsonElement input)
    {
        // Claude is continuing because another Stop hook blocked; the turn isn't really over.
        if (input.TryGetProperty("stop_hook_active", out var active) && active.ValueKind == JsonValueKind.True)
        {
            return null;
        }

        var summary = Text(input, "last_assistant_message");
        return new AttentionRequest
        {
            Kind = AttentionKind.Notify,
            Title = "Claude finished",
            Message = string.IsNullOrWhiteSpace(summary) ? "The turn is complete." : Truncate(summary.Trim(), MaxSummaryLength),
            Level = AttentionLevel.Success,
        };
    }

    private static AttentionRequest FromPermissionRequest(JsonElement input)
    {
        var tool = Text(input, "tool_name") ?? "a tool";
        var toolInput = input.TryGetProperty("tool_input", out var ti) ? ti : default;
        var options = Suggestions(input) is null
            ? new[] { AllowOption, DenyOption }
            : [AllowOption, AlwaysAllowOption, DenyOption];

        return new AttentionRequest
        {
            Kind = AttentionKind.Ask,
            Title = $"Allow {DisplayName(tool)}?",
            Message = Describe(tool, toolInput, Text(input, "cwd")),
            Level = AttentionLevel.Warning,
            Options = options,
            OptionReasons = options.Contains(AlwaysAllowOption)
                ? new Dictionary<string, string> { [AlwaysAllowOption] = "also apply Claude Code's suggested permission rule" }
                : new Dictionary<string, string>(),
            AllowFreeText = true,
            FreeTextPlaceholder = "Optional note to Claude (sent with Deny)…",
            TimeoutSeconds = PermissionPopupSeconds,
        };
    }

    private static string Describe(string tool, JsonElement toolInput, string? cwd)
    {
        if (toolInput.ValueKind != JsonValueKind.Object)
        {
            return "";
        }

        string? Field(string name) => Text(toolInput, name);

        switch (tool)
        {
            case "Bash" or "PowerShell" when Field("command") is { } command:
                var description = Field("description") is { Length: > 0 } d ? d + "\n\n" : "";
                return description + Fence(Truncate(command, MaxDetailLength));

            case "Edit" or "MultiEdit" or "Write" or "Read" or "NotebookEdit" when (Field("file_path") ?? Field("notebook_path")) is { } path:
                return $"`{Relative(path, cwd)}`";

            case "WebFetch" when Field("url") is { } url:
                return url;

            case "WebSearch" when Field("query") is { } query:
                return $"Search: {query}";
        }

        var json = JsonSerializer.Serialize(toolInput, new JsonSerializerOptions { WriteIndented = true });
        return Fence(Truncate(json, MaxDetailLength));
    }

    /// <summary>mcp__server__tool reads as "server · tool".</summary>
    private static string DisplayName(string tool)
    {
        var parts = tool.Split("__");
        return parts.Length >= 3 && parts[0] == "mcp" ? $"{parts[1]} · {string.Join("__", parts[2..])}" : tool;
    }

    private static JsonElement? Suggestions(JsonElement input) =>
        input.TryGetProperty("permission_suggestions", out var s) && s.ValueKind == JsonValueKind.Array && s.GetArrayLength() > 0
            ? s
            : null;

    private static string Fence(string text) => $"```\n{text.Replace("```", "'''")}\n```";

    private static string Relative(string path, string? cwd)
    {
        if (string.IsNullOrEmpty(cwd))
        {
            return path;
        }

        var relative = Path.GetRelativePath(cwd, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path : relative;
    }

    private static string FolderName(string? cwd) =>
        string.IsNullOrEmpty(cwd) ? "" : Path.GetFileName(cwd.TrimEnd('\\', '/'));

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max] + "…";

    private static bool Is(string? choice, string option) => string.Equals(choice, option, StringComparison.OrdinalIgnoreCase);

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

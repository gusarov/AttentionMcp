using System.Text.Json.Nodes;

namespace AttentionMcp.Core;

/// <summary>
/// Adds and removes the Attention MCP hooks in a Claude Code settings.json document, leaving every other hook
/// and setting untouched. Our entries are recognised by their command, so installing again replaces them.
/// </summary>
public sealed class ClaudeCodeSettings
{
    public const string HookVerb = "claude-hook";

    /// <summary>Seconds Claude Code lets the permission hook run; the popup gives up a little earlier.</summary>
    public const int PermissionHookTimeoutSeconds = 600;

    private const string ServerExeName = "AttentionMcp.Server";

    /// <summary>Installs the hooks; returns whether the document changed.</summary>
    public bool Install(JsonObject settings, string serverExePath, bool permissionPopups, bool stopNotifications = true)
    {
        var before = settings.ToJsonString();
        Uninstall(settings);

        var command = Path.GetFullPath(serverExePath);
        var hooks = settings["hooks"] as JsonObject ?? new JsonObject();
        settings["hooks"] = hooks;

        // With permission popups, PermissionRequest already covers permission prompts; don't announce them twice.
        Add(hooks, "Notification", permissionPopups ? "idle_prompt|elicitation_dialog" : "permission_prompt|idle_prompt|elicitation_dialog", command, 30);
        if (stopNotifications)
        {
            Add(hooks, "Stop", null, command, 30);
        }
        if (permissionPopups)
        {
            Add(hooks, "PermissionRequest", null, command, PermissionHookTimeoutSeconds);
        }

        return before != settings.ToJsonString();
    }

    /// <summary>Removes our hooks and any group or event they leave empty; returns whether anything was removed.</summary>
    public bool Uninstall(JsonObject settings)
    {
        if (settings["hooks"] is not JsonObject hooks)
        {
            return false;
        }

        var removed = false;
        foreach (var (eventName, groupsNode) in hooks.ToList())
        {
            if (groupsNode is not JsonArray groups)
            {
                continue;
            }

            foreach (var group in groups.OfType<JsonObject>().ToList())
            {
                if (group["hooks"] is not JsonArray entries)
                {
                    continue;
                }

                foreach (var entry in entries.Where(IsOurs).ToList())
                {
                    entries.Remove(entry);
                    removed = true;
                }

                if (entries.Count == 0)
                {
                    groups.Remove(group);
                }
            }

            if (groups.Count == 0)
            {
                hooks.Remove(eventName);
            }
        }

        if (hooks.Count == 0)
        {
            settings.Remove("hooks");
        }

        return removed;
    }

    public bool IsInstalled(JsonObject settings) =>
        settings["hooks"] is JsonObject hooks
        && hooks.Select(p => p.Value).OfType<JsonArray>()
            .SelectMany(groups => groups.OfType<JsonObject>())
            .Select(group => group["hooks"]).OfType<JsonArray>()
            .Any(entries => entries.Any(IsOurs));

    private static bool IsOurs(JsonNode? entry)
    {
        if (entry is not JsonObject hook || hook["command"] is not JsonValue commandValue || !commandValue.TryGetValue<string>(out var command))
        {
            return false;
        }

        var args = hook["args"] is JsonArray array ? string.Join(' ', array.Select(a => a?.ToString())) : "";
        return command.Contains(ServerExeName, StringComparison.OrdinalIgnoreCase)
            && (command + " " + args).Contains(HookVerb, StringComparison.OrdinalIgnoreCase);
    }

    private static void Add(JsonObject hooks, string eventName, string? matcher, string command, int timeoutSeconds)
    {
        var groups = hooks[eventName] as JsonArray ?? new JsonArray();
        hooks[eventName] = groups;

        var group = new JsonObject();
        if (matcher is not null)
        {
            group["matcher"] = matcher;
        }

        // Exec form (command + args) runs the .exe directly, so the path needs no shell quoting.
        group["hooks"] = new JsonArray(new JsonObject
        {
            ["type"] = "command",
            ["command"] = command,
            ["args"] = new JsonArray(HookVerb),
            ["timeout"] = timeoutSeconds,
        });
        groups.Add(group);
    }
}

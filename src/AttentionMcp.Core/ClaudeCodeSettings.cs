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

    /// <summary>The hook <c>install-claude-code --wake</c> adds: <c>wait-mail --hook</c>, run in the background.</summary>
    public const string WakeVerb = "wait-mail";

    /// <summary>
    /// When the waiter is started: at every turn end, and when a session starts or resumes. Without the second, a session
    /// whose process was restarted (the desktop app restarted, say) has no waiter until its next turn ends, so mail can't
    /// wake it; one waiter per session is kept by the waiter's own lock.
    /// </summary>
    public static readonly IReadOnlyList<string> WakeEvents = ["Stop", "SessionStart"];

    /// <summary>Seconds the wake hook may wait for mail; a waiter that runs out exits quietly and the next turn end starts another.</summary>
    public const int WakeHookTimeoutSeconds = 86400;

    /// <summary>Installs the mail wake hook; returns whether the document changed.</summary>
    public bool InstallWake(JsonObject settings, string serverExePath)
    {
        var before = settings.ToJsonString();
        UninstallWake(settings);
        var hooks = settings["hooks"] as JsonObject ?? new JsonObject();
        settings["hooks"] = hooks;
        foreach (var eventName in WakeEvents)
        {
            var groups = hooks[eventName] as JsonArray ?? new JsonArray();
            hooks[eventName] = groups;

            // asyncRewake: runs in the background and wakes the idle session when it exits with code 2.
            groups.Add(new JsonObject
            {
                ["hooks"] = new JsonArray(new JsonObject
                {
                    ["type"] = "command",
                    ["command"] = Path.GetFullPath(serverExePath),
                    ["args"] = new JsonArray(WakeVerb, "--hook", "--timeout", (WakeHookTimeoutSeconds - 60).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    ["asyncRewake"] = true,
                    ["timeout"] = WakeHookTimeoutSeconds,
                }),
            });
        }

        return before != settings.ToJsonString();
    }

    /// <summary>Removes the mail wake hook; returns whether it was there.</summary>
    public bool UninstallWake(JsonObject settings) => Remove(settings, entry => IsOurs(entry, WakeVerb));

    public bool IsWakeInstalled(JsonObject settings) => Find(settings, entry => IsOurs(entry, WakeVerb));

    /// <summary>Removes our notification hooks and any group or event they leave empty; returns whether anything was removed.</summary>
    public bool Uninstall(JsonObject settings) => Remove(settings, entry => IsOurs(entry, HookVerb));

    private static bool Remove(JsonObject settings, Func<JsonNode?, bool> ours)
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

                foreach (var entry in entries.Where(ours).ToList())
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

    public bool IsInstalled(JsonObject settings) => Find(settings, entry => IsOurs(entry, HookVerb));

    private static bool Find(JsonObject settings, Func<JsonNode?, bool> ours) =>
        settings["hooks"] is JsonObject hooks
        && hooks.Select(p => p.Value).OfType<JsonArray>()
            .SelectMany(groups => groups.OfType<JsonObject>())
            .Select(group => group["hooks"]).OfType<JsonArray>()
            .Any(entries => entries.Any(ours));

    private static bool IsOurs(JsonNode? entry, string verb)
    {
        if (entry is not JsonObject hook || hook["command"] is not JsonValue commandValue || !commandValue.TryGetValue<string>(out var command))
        {
            return false;
        }

        var args = hook["args"] is JsonArray array ? string.Join(' ', array.Select(a => a?.ToString())) : "";
        return command.Contains(ServerExeName, StringComparison.OrdinalIgnoreCase)
            && (command + " " + args).Contains(verb, StringComparison.OrdinalIgnoreCase);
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

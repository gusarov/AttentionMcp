using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AttentionMcp.Core;

/// <summary>The GitHub Copilot apps <c>install-copilot</c> configures, each with its own MCP config file and shape.</summary>
public enum CopilotApp
{
    Cli,
    VsCode,
    VisualStudio,
}

/// <summary>
/// Registers the hub bridge (<c>AttentionMcp.Server hub-bridge --agent …</c>) as the <c>attention</c> MCP server in a
/// Copilot app's config, leaving every other server untouched. Each app and account gets its own agent id, so two
/// Copilot accounts (or two apps) never share an inbox, and they can message each other.
/// </summary>
public sealed partial class CopilotSettings
{
    public const string ServerName = "attention";
    public const string BridgeVerb = "hub-bridge";

    public static readonly JsonDocumentOptions JsonOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>The agent id the hub keys as machine/id, e.g. copilot-vscode/gusarov.</summary>
    public static string AgentId(CopilotApp app, string account) => $"{AppName(app)}/{Account(account)}";

    /// <summary>The readable name the hub shows for a bridge's agent id, e.g. "Copilot in VS Code (gusarov)".</summary>
    public static string Title(string agentId)
    {
        var slash = agentId.IndexOf('/');
        var (app, account) = slash < 0 ? (agentId, "") : (agentId[..slash], agentId[(slash + 1)..]);
        var name = app switch
        {
            "copilot-cli" => "Copilot CLI",
            "copilot-vscode" => "Copilot in VS Code",
            "copilot-vs" => "Copilot in Visual Studio",
            "codex" => "Codex",
            _ => app,
        };
        return account.Length > 0 ? $"{name} ({account})" : name;
    }

    public static string AppName(CopilotApp app) => app switch
    {
        CopilotApp.Cli => "copilot-cli",
        CopilotApp.VsCode => "copilot-vscode",
        CopilotApp.VisualStudio => "copilot-vs",
        _ => throw new ArgumentOutOfRangeException(nameof(app), app, null),
    };

    /// <summary>
    /// An account name the hub accepts in a key: lower case letters, digits and dashes. GitHub logins already are, except
    /// managed (corporate) users, whose logins end in _shortcode.
    /// </summary>
    public static string Account(string account)
    {
        var cleaned = NotAllowed().Replace(account.Trim().ToLowerInvariant(), "-").Trim('-');
        if (cleaned.Length == 0)
        {
            throw new ArgumentException($"'{account}' has no letters or digits to name an account with.", nameof(account));
        }

        return cleaned.Length > 48 ? cleaned[..48] : cleaned;
    }

    /// <summary>The login Copilot CLI last signed in with, from its config.json (which may hold comments); null if none.</summary>
    public static string? CopilotCliLogin(string configJson)
    {
        var node = JsonNode.Parse(configJson, documentOptions: JsonOptions);
        return node?["lastLoggedInUser"]?["login"]?.GetValue<string>();
    }

    /// <summary>Sets the attention server in an app's MCP config document; returns whether it changed.</summary>
    public bool Install(JsonObject config, CopilotApp app, string serverExePath, string agentId)
    {
        var before = config.ToJsonString();
        var servers = Servers(config, app);
        var entry = new JsonObject
        {
            ["type"] = "stdio",
            ["command"] = Path.GetFullPath(serverExePath),
            ["args"] = new JsonArray(BridgeVerb, "--agent", agentId),
        };
        if (app == CopilotApp.Cli)
        {
            entry["tools"] = new JsonArray("*");
        }

        servers[ServerName] = entry;
        return before != config.ToJsonString();
    }

    /// <summary>Removes the attention server; returns whether it was there.</summary>
    public bool Uninstall(JsonObject config, CopilotApp app) =>
        config[ServersKey(app)] is JsonObject servers && servers.Remove(ServerName);

    /// <summary>The agent id an installed entry uses, or null when the app has no attention bridge.</summary>
    public string? InstalledAgent(JsonObject config, CopilotApp app)
    {
        if (config[ServersKey(app)]?[ServerName]?["args"] is not JsonArray args)
        {
            return null;
        }

        var list = args.Select(a => a?.ToString()).ToList();
        var at = list.IndexOf("--agent");
        return list.Contains(BridgeVerb) && at >= 0 && at + 1 < list.Count ? list[at + 1] : null;
    }

    // Copilot CLI and Claude Desktop use mcpServers; VS Code and Visual Studio use servers.
    private static string ServersKey(CopilotApp app) => app == CopilotApp.Cli ? "mcpServers" : "servers";

    private static JsonObject Servers(JsonObject config, CopilotApp app)
    {
        var key = ServersKey(app);
        if (config[key] is not JsonObject servers)
        {
            servers = new JsonObject();
            config[key] = servers;
        }

        return servers;
    }

    [GeneratedRegex("[^a-z0-9-]+")]
    private static partial Regex NotAllowed();
}

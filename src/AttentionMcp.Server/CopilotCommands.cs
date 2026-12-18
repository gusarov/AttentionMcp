using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AttentionMcp.Core;
using AttentionMcp.Core.Hub;

namespace AttentionMcp.Server;

/// <summary>
/// <c>install-copilot</c> / <c>uninstall-copilot</c>: registers the hub bridge in Copilot CLI, VS Code and Visual Studio,
/// each as its own agent (copilot-cli/&lt;account&gt;, copilot-vscode/&lt;account&gt;, copilot-vs/&lt;account&gt;).
/// </summary>
public sealed class CopilotCommands
{
    private static readonly JsonSerializerOptions Readable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly CopilotSettings _settings = new();
    private readonly ClaudeCodeInstructions _instructions = new();

    public static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public static string CopilotHome => Environment.GetEnvironmentVariable("COPILOT_HOME") is { Length: > 0 } home ? home : Path.Combine(Home, ".copilot");

    /// <summary>Where each app reads its user-wide MCP servers.</summary>
    public static string ConfigPath(CopilotApp app) => app switch
    {
        CopilotApp.Cli => Path.Combine(CopilotHome, "mcp-config.json"),
        CopilotApp.VsCode => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Code", "User", "mcp.json"),
        CopilotApp.VisualStudio => Path.Combine(Home, ".mcp.json"),
        _ => throw new ArgumentOutOfRangeException(nameof(app), app, null),
    };

    public int Install(Dictionary<string, List<string>> options)
    {
        if (HubConfig.Load() is not { } hub || !File.Exists(hub.AgentToken.Path))
        {
            throw new InvalidOperationException("install-copilot needs hub mode on this PC first: AttentionMcp.Server hub-token --hub-url URL, then install-claude-code --hub.");
        }

        var account = AccountOf(options);
        var dryRun = options.ContainsKey("dry-run");
        var exe = ClaudeCodeCommands.ServerExePath();
        foreach (var app in AppsOf(options))
        {
            var path = ConfigPath(app);
            var config = Load(path);
            var agent = CopilotSettings.AgentId(app, account);
            var changed = _settings.Install(config, app, exe, agent);
            if (dryRun)
            {
                Console.WriteLine($"Would write {path} (agent {agent}):");
                Console.WriteLine(config.ToJsonString(Readable));
            }
            else if (changed)
            {
                ClaudeCodeCommands.Save(path, config.ToJsonString(Readable) + Environment.NewLine);
                Console.WriteLine($"{CopilotSettings.AppName(app)}: attention → hub bridge as agent {agent} ({path}).");
            }
            else
            {
                Console.WriteLine($"{CopilotSettings.AppName(app)}: already up to date ({path}).");
            }
        }

        // Copilot CLI reads always-on instructions from here; VS Code and Visual Studio get the bridge's server instructions.
        var instructionsPath = Path.Combine(CopilotHome, "copilot-instructions.md");
        var existing = File.Exists(instructionsPath) ? File.ReadAllText(instructionsPath) : "";
        var guidance = _instructions.ForMode(_instructions.BodyOf(ClaudeCodeCommands.EmbeddedSkill()), hub: true);
        var updated = _instructions.Upsert(existing, guidance);
        if (dryRun)
        {
            Console.WriteLine($"Would write the attention guidance block into {instructionsPath}.");
        }
        else if (updated != existing)
        {
            ClaudeCodeCommands.Save(instructionsPath, updated);
            Console.WriteLine($"Attention guidance added to {instructionsPath}.");
        }

        Console.WriteLine("Restart the Copilot apps (or reload their MCP servers) to pick up the changes.");
        return 0;
    }

    public int Uninstall(Dictionary<string, List<string>> options)
    {
        foreach (var app in AppsOf(options))
        {
            var path = ConfigPath(app);
            if (!File.Exists(path))
            {
                continue;
            }

            var config = Load(path);
            if (_settings.Uninstall(config, app))
            {
                ClaudeCodeCommands.Save(path, config.ToJsonString(Readable) + Environment.NewLine);
                Console.WriteLine($"{CopilotSettings.AppName(app)}: attention removed ({path}).");
            }
        }

        var instructionsPath = Path.Combine(CopilotHome, "copilot-instructions.md");
        if (File.Exists(instructionsPath))
        {
            if (_instructions.Remove(File.ReadAllText(instructionsPath)) is { } updated)
            {
                ClaudeCodeCommands.Save(instructionsPath, updated);
                Console.WriteLine($"Attention guidance removed from {instructionsPath}.");
            }
        }

        return 0;
    }

    /// <summary>--account wins; else the login Copilot CLI last signed in with.</summary>
    private static string AccountOf(Dictionary<string, List<string>> options)
    {
        if (options.TryGetValue("account", out var given) && given.LastOrDefault() is { Length: > 0 } account)
        {
            return CopilotSettings.Account(account);
        }

        var cliConfig = Path.Combine(CopilotHome, "config.json");
        string? login = null;
        if (File.Exists(cliConfig))
        {
            try
            {
                login = CopilotSettings.CopilotCliLogin(File.ReadAllText(cliConfig));
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"{cliConfig} isn't valid JSON, so the account can't be read from it; pass --account NAME.", ex);
            }
        }

        return login is { Length: > 0 }
            ? CopilotSettings.Account(login)
            : throw new ArgumentException("No Copilot CLI login found; pass --account NAME (e.g. your GitHub login), so each account is its own agent.");
    }

    /// <summary>--apps cli,vscode,vs; default all three.</summary>
    private static IReadOnlyList<CopilotApp> AppsOf(Dictionary<string, List<string>> options)
    {
        if (!options.TryGetValue("apps", out var given) || given.Count == 0)
        {
            return [CopilotApp.Cli, CopilotApp.VsCode, CopilotApp.VisualStudio];
        }

        return given.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(name => name.ToLowerInvariant() switch
            {
                "cli" => CopilotApp.Cli,
                "vscode" or "code" => CopilotApp.VsCode,
                "vs" or "visualstudio" => CopilotApp.VisualStudio,
                _ => throw new ArgumentException($"Unknown app '{name}' in --apps; use cli, vscode and/or vs."),
            })
            .Distinct()
            .ToList();
    }

    private static JsonObject Load(string path)
    {
        if (!File.Exists(path))
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(File.ReadAllText(path), documentOptions: CopilotSettings.JsonOptions) as JsonObject ?? new JsonObject();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{path} is not valid JSON; fix it first.", ex);
        }
    }
}

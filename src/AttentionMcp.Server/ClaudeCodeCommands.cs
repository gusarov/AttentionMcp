using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AttentionMcp.Core;
using AttentionMcp.Core.Hub;

namespace AttentionMcp.Server;

/// <summary>
/// Claude Code integration: the <c>claude-hook</c> handler Claude Code runs for its hook events, and the
/// <c>install-claude-code</c> / <c>uninstall-claude-code</c> commands that register it.
/// </summary>
public sealed class ClaudeCodeCommands
{
    public const string McpServerName = "attention";

    private readonly AttentionClient _client;
    private readonly ClaudeCodeHook _hook = new();
    private readonly ClaudeCodeSettings _settings = new();
    private readonly ClaudeCodeInstructions _instructions = new();

    public ClaudeCodeCommands(AttentionClient client)
    {
        _client = client;
    }

    /// <summary>
    /// Handles one hook event from stdin. Always exits 0: a failure here must never break the Claude Code session,
    /// and printing nothing leaves every decision to Claude Code's own UI.
    /// </summary>
    public async Task<int> RunHookAsync(TextReader stdin, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        var json = await stdin.ReadToEndAsync(cancellationToken);
        using var document = ParseOrNull(json, stderr);
        if (document is null || _hook.CreateRequest(document.RootElement) is not { } created)
        {
            return 0;
        }

        var request = created with { Origin = new OriginProvider().For("Claude Code") };

        try
        {
            var submitted = Require(await _client.SubmitAsync(request, cancellationToken)).Response!;
            if (request.Kind != AttentionKind.Ask)
            {
                return 0;
            }

            var response = Require(await _client.WaitOwnedAsync(submitted.RequestId, request.TimeoutSeconds + 5, cancellationToken)).Response!;
            if (_hook.CreateOutput(document.RootElement, response) is { } output)
            {
                await stdout.WriteLineAsync(output.AsMemory(), cancellationToken);
            }
        }
        catch (Exception ex) when (ex is AttentionHostUnavailableException or InvalidOperationException or IOException)
        {
            // Tolerable: the popup is a convenience; Claude Code still shows its own prompt. Logged to stderr for `claude --debug`.
            await stderr.WriteLineAsync($"attention hook: {ex}");
        }

        return 0;
    }

    public async Task<int> InstallAsync(Dictionary<string, List<string>> options, CancellationToken cancellationToken)
    {
        var exe = ServerExePath();
        var path = SettingsPath(options);
        var settings = Load(path);
        var permissionPopups = !options.ContainsKey("no-permissions");
        var stopNotifications = !options.ContainsKey("no-stop");
        var dryRun = options.ContainsKey("dry-run");

        // Hooks raise popups the model didn't choose (and the hub never carries them), so they are opt-in.
        var hooks = options.ContainsKey("hooks");
        var changed = hooks ? _settings.Install(settings, exe, permissionPopups, stopNotifications) : _settings.Uninstall(settings);
        if (dryRun)
        {
            Console.WriteLine($"Would write {path}:");
            Console.WriteLine(settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        else if (changed)
        {
            Save(path, settings);
            Console.WriteLine(hooks
                ? $"Hooks installed in {path} ({string.Join(", ", new[] { "Notification", stopNotifications ? "Stop" : null, permissionPopups ? "PermissionRequest" : null }.OfType<string>())})."
                : $"Attention hooks removed from {path} (pass --hooks to install them).");
        }
        else
        {
            Console.WriteLine(hooks ? $"Hooks already up to date in {path}." : $"No Attention hooks in {path}.");
        }

        var hub = options.ContainsKey("hub");
        HubConfig? hubConfig = null;
        if (hub)
        {
            var given = options.TryGetValue("hub-url", out var urls) ? urls.LastOrDefault() : null;
            hubConfig = HubConfig.Parse(given) is { } url ? new HubConfig(url) : HubConfig.Load(null, HubConfig.FilePath);
            if (hubConfig is null)
            {
                throw new ArgumentException("--hub needs --hub-url <https://your-hub/> the first time; it is saved for later runs.");
            }
        }

        var memoryPath = Path.Combine(Path.GetDirectoryName(path)!, "CLAUDE.md");
        if (options.ContainsKey("no-instructions"))
        {
            RemoveInstructions(memoryPath);
        }
        else
        {
            InstallInstructions(memoryPath, hub, dryRun);
        }

        if (hubConfig is not null)
        {
            if (!dryRun)
            {
                hubConfig.Save(HubConfig.FilePath);
            }

            if (!options.ContainsKey("no-mcp"))
            {
                await RegisterHubAsync(exe, hubConfig, dryRun, cancellationToken);
                WriteChannelConfig(exe, dryRun);
            }
        }
        else
        {
            // Local mode (the default). Leaving hub mode drops its config and its http registration.
            var leavingHub = File.Exists(HubConfig.FilePath);
            if (leavingHub && !dryRun)
            {
                File.Delete(HubConfig.FilePath);
                File.Delete(ChannelConfigPath);
                Console.WriteLine($"Hub mode turned off ({HubConfig.FilePath} removed).");
            }

            if (!options.ContainsKey("no-mcp"))
            {
                if (leavingHub && !dryRun)
                {
                    await RunClaudeAsync(["mcp", "remove", "--scope", "user", McpServerName], cancellationToken);
                }

                await RegisterMcpServerAsync(exe, dryRun, cancellationToken);
            }
        }

        Console.WriteLine("Restart open Claude Code sessions to pick up the changes.");
        return 0;
    }

    public async Task<int> UninstallAsync(Dictionary<string, List<string>> options, CancellationToken cancellationToken)
    {
        var path = SettingsPath(options);
        if (File.Exists(path))
        {
            var settings = Load(path);
            if (_settings.Uninstall(settings))
            {
                Save(path, settings);
                Console.WriteLine($"Hooks removed from {path}.");
            }
            else
            {
                Console.WriteLine($"No Attention MCP hooks in {path}.");
            }
        }

        RemoveInstructions(Path.Combine(Path.GetDirectoryName(path)!, "CLAUDE.md"));

        if (!options.ContainsKey("no-mcp"))
        {
            var (code, output) = await RunClaudeAsync(["mcp", "remove", "--scope", "user", McpServerName], cancellationToken);
            Console.WriteLine(code is null ? "Claude Code CLI not found; remove the MCP server with: claude mcp remove --scope user attention" : output.Trim());
        }

        return 0;
    }

    /// <summary>Keeps the usage guidance as a marked block in CLAUDE.md, so every session has it in context.</summary>
    private void InstallInstructions(string memoryPath, bool hub, bool dryRun)
    {
        var existing = File.Exists(memoryPath) ? File.ReadAllText(memoryPath) : "";
        var updated = _instructions.Upsert(existing, _instructions.ForMode(_instructions.BodyOf(EmbeddedSkill()), hub));
        if (dryRun)
        {
            Console.WriteLine($"Would write the attention guidance block into {memoryPath}.");
        }
        else if (updated != existing)
        {
            Save(memoryPath, updated);
            Console.WriteLine($"Attention guidance added to {memoryPath}.");
        }
        else
        {
            Console.WriteLine($"Attention guidance already up to date in {memoryPath}.");
        }
    }

    private void RemoveInstructions(string memoryPath)
    {
        if (File.Exists(memoryPath) && _instructions.Remove(File.ReadAllText(memoryPath)) is { } updated)
        {
            Save(memoryPath, updated);
            Console.WriteLine($"Attention guidance removed from {memoryPath}.");
        }
    }

    /// <summary>skills/attention/SKILL.md, the guidance shared with other clients, built into the server.</summary>
    private static string EmbeddedSkill()
    {
        using var stream = typeof(ClaudeCodeCommands).Assembly.GetManifestResourceStream("attention-skill.md")
            ?? throw new InvalidOperationException("The attention-skill.md resource is missing from the build.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private async Task RegisterMcpServerAsync(string exe, bool dryRun, CancellationToken cancellationToken)
    {
        string[] add = ["mcp", "add", "--transport", "stdio", "--scope", "user", McpServerName, "--", exe];
        var manual = $"claude {string.Join(' ', add.Select(Quote))}";
        if (dryRun)
        {
            Console.WriteLine($"Would run: {manual}");
            return;
        }

        var (getCode, _) = await RunClaudeAsync(["mcp", "get", McpServerName], cancellationToken);
        if (getCode is null)
        {
            Console.WriteLine($"Claude Code CLI not found on PATH. Register the MCP server with:\n  {manual}");
            return;
        }

        if (getCode == 0)
        {
            Console.WriteLine($"MCP server '{McpServerName}' is already registered (claude mcp get {McpServerName}).");
            return;
        }

        var (addCode, output) = await RunClaudeAsync(add, cancellationToken);
        Console.WriteLine(addCode == 0
            ? $"MCP server '{McpServerName}' registered for all projects."
            : $"claude mcp add failed ({addCode}): {output.Trim()}\nRegister it manually with:\n  {manual}");
    }

    /// <summary>
    /// The remote Attention Hub as the "attention" MCP server, replacing the local stdio one. Its headers come from
    /// <c>hub-headers</c> at every connect, so the token stays in ~/.pat and each session sends its own Open link.
    /// </summary>
    private async Task RegisterHubAsync(string exe, HubConfig hub, bool dryRun, CancellationToken cancellationToken)
    {
        var mcpUrl = new Uri(hub.Url, "api/mcp").ToString();
        var entry = new JsonObject
        {
            ["type"] = "http",
            ["url"] = mcpUrl,
            ["headersHelper"] = $"\"{exe}\" {HubHeadersVerb}",
        }.ToJsonString();
        string[] add = ["mcp", "add-json", "--scope", "user", McpServerName, entry];
        if (dryRun)
        {
            Console.WriteLine($"Would replace the '{McpServerName}' MCP server with: claude {string.Join(' ', add.Select(Quote))}");
            return;
        }

        var (removeCode, _) = await RunClaudeAsync(["mcp", "remove", "--scope", "user", McpServerName], cancellationToken);
        if (removeCode is null)
        {
            Console.WriteLine($"Claude Code CLI not found on PATH. Register the hub with:\n  claude {string.Join(' ', add.Select(Quote))}");
            return;
        }

        var (addCode, output) = await RunClaudeAsync(add, cancellationToken);
        Console.WriteLine(addCode == 0
            ? $"MCP server '{McpServerName}' now points at the Attention Hub ({mcpUrl})."
            : $"claude mcp add-json failed ({addCode}): {output.Trim()}");
        foreach (var (token, use) in new[] { (hub.AgentToken, "agents"), (hub.NotifierToken, "the desktop notifier") })
        {
            if (!File.Exists(token.Path))
            {
                Console.WriteLine($"No hub token for {use} yet: put it in {token.Path}.");
            }
        }

        Console.WriteLine("Restart the attention host (stop-host, then ping --start) so it connects to the hub.");
    }

    public const string HubHeadersVerb = "hub-headers";

    /// <summary>
    /// The agent-mail channel lives in its own MCP config, not in the user's: Claude Code silently drops channel pushes in
    /// a session started without channels and never confirms delivery, so such a session would acknowledge mail nobody saw.
    /// </summary>
    public static string ChannelConfigPath { get; } = Path.Combine(Path.GetDirectoryName(HubConfig.FilePath)!, "channel.mcp.json");

    private static void WriteChannelConfig(string exe, bool dryRun)
    {
        var config = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                [ChannelServer.ServerName] = new JsonObject { ["command"] = exe, ["args"] = new JsonArray(ChannelServer.Verb) },
            },
        };
        var start = $"claude --mcp-config \"{ChannelConfigPath}\" --dangerously-load-development-channels server:{ChannelServer.ServerName}";
        if (dryRun)
        {
            Console.WriteLine($"Would write {ChannelConfigPath} for the agent-mail channel.");
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ChannelConfigPath)!);
            File.WriteAllText(ChannelConfigPath, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
        }

        Console.WriteLine($"Agent mail arrives by itself in sessions started with:\n  {start}\n(add --resume <id> to resume one; other sessions use check_inbox).");
    }

    /// <summary>
    /// Claude Code's headersHelper for the hub: prints the bearer token, this machine's name and, inside the Claude desktop
    /// app, a link back to the calling session.
    /// </summary>
    public static int PrintHubHeaders(TextWriter stdout, TextWriter stderr)
    {
        string token;
        try
        {
            var config = HubConfig.Load() ?? throw new HubException($"Hub mode isn't configured ({HubConfig.FilePath} is missing); run install-claude-code --hub --hub-url URL.");
            token = config.AgentToken.Read();
        }
        catch (Exception ex) when (ex is HubException or InvalidOperationException)
        {
            // Claude Code reports a failed helper and connects without headers; the message says which file is missing.
            stderr.WriteLine($"attention hub-headers: {ex}");
            return 1;
        }

        stdout.WriteLine(HubIdentity.Headers(token, Environment.MachineName, SessionLinks.FromEnvironment()).ToJsonString());
        return 0;
    }

    /// <summary>Runs the Claude Code CLI; the exit code is null when it isn't installed.</summary>
    private static async Task<(int? Code, string Output)> RunClaudeAsync(string[] args, CancellationToken cancellationToken)
    {
        // npm installs claude as a .cmd shim, which only cmd can start.
        var start = new ProcessStartInfo("cmd.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("/d");
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("claude");
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start cmd.exe.");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await stdout + await stderr;

        // cmd reports an unknown command with exit code 9009.
        return process.ExitCode == 9009 ? (null, output) : (process.ExitCode, output);
    }

    private static JsonDocument? ParseOrNull(string json, TextWriter stderr)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            // Tolerable: not a hook payload; there is nothing to show. Logged for `claude --debug`.
            stderr.WriteLine($"attention hook: stdin is not hook JSON: {ex}");
            return null;
        }
    }

    private static IpcReply Require(IpcReply reply) =>
        reply.Ok ? reply : throw new InvalidOperationException(reply.Error);

    private static string ServerExePath() =>
        Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine the server executable path.");

    /// <summary>User settings: %CLAUDE_CONFIG_DIR%\settings.json, else ~\.claude\settings.json.</summary>
    private static string SettingsPath(Dictionary<string, List<string>> options)
    {
        if (options.TryGetValue("settings", out var explicitPath) && explicitPath.LastOrDefault() is { } given)
        {
            return Path.GetFullPath(given);
        }

        var configDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        return Path.Combine(
            string.IsNullOrEmpty(configDir) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude") : configDir,
            "settings.json");
    }

    private static JsonObject Load(string path)
    {
        if (!File.Exists(path))
        {
            return new JsonObject();
        }

        try
        {
            return JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                ?? throw new InvalidOperationException($"{path} does not contain a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{path} is not valid JSON; fix it or pass --settings.", ex);
        }
    }

    /// <summary>Keeps the previous file as &lt;name&gt;.attention-backup, then writes atomically.</summary>
    private static void Save(string path, JsonObject settings) =>
        Save(path, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);

    private static void Save(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path))
        {
            File.Copy(path, path + ".attention-backup", overwrite: true);
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    private static string Quote(string arg) => arg.Contains(' ') ? $"\"{arg}\"" : arg;
}

using AttentionMcp.Core;
using AttentionMcp.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var endpoint = AttentionEndpoint.ForCurrentUser();
var serializer = new IpcSerializer();
var client = new AttentionClient(endpoint, serializer, new HostProcessLauncher());

if (args.Length > 0 && CommandLine.Verbs.Contains(args[0], StringComparer.OrdinalIgnoreCase))
{
    // Claude Code and scripts read our output as UTF-8; the console's own code page turns other alphabets into "?".
    Console.OutputEncoding = new System.Text.UTF8Encoding(false);
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    // In hub mode (a configured hub and its agent token), scripts talk to the hub; otherwise to the local host over the pipe.
    var hubConfig = AttentionMcp.Core.Hub.HubConfig.Load();
    var hub = hubConfig is not null && File.Exists(hubConfig.AgentToken.Path)
        ? new AttentionMcp.Core.Hub.HubClient(
            // wait-mail long-polls for up to ten minutes; everything else is a quick call.
            new HttpClient { Timeout = string.Equals(args[0], CommandLine.WaitMailVerb, StringComparison.OrdinalIgnoreCase) ? TimeSpan.FromMinutes(11) : TimeSpan.FromSeconds(30) },
            hubConfig.Url,
            hubConfig.AgentToken,
            serializer,
            // Same identity as the session's own MCP calls, so wait-mail reads this session's mail.
            AttentionMcp.Core.Hub.AgentIdentity.FromEnvironment(),
            // The waiter reads the inbox every couple of minutes; that tells the hub this session is listening.
            string.Equals(args[0], CommandLine.WaitMailVerb, StringComparison.OrdinalIgnoreCase) ? AttentionMcp.Core.Hub.HubCallRole.Listener : AttentionMcp.Core.Hub.HubCallRole.Agent)
        : null;
    return await new CommandLine(client, serializer, hub).RunAsync(args, cts.Token);
}

if (args.Length > 0 && string.Equals(args[0], AttentionMcp.Core.CopilotSettings.BridgeVerb, StringComparison.OrdinalIgnoreCase))
{
    // hub-bridge --agent <app/account>: a stdio MCP server forwarding every tool to the hub, for Copilot apps.
    var agentAt = Array.FindIndex(args, a => string.Equals(a, "--agent", StringComparison.OrdinalIgnoreCase));
    var agentId = agentAt >= 0 && agentAt + 1 < args.Length ? args[agentAt + 1] : null;
    // A Copilot CLI session is its own agent when Copilot says which session started this bridge; else the account is.
    var agent = (agentId is null ? null : AttentionMcp.Core.Hub.HarnessSessions.CopilotSession(agentId, Environment.GetEnvironmentVariable))
        ?? AttentionMcp.Core.Hub.AgentIdentity.Create(null, agentId, agentId is null ? null : AttentionMcp.Core.CopilotSettings.Title(agentId));
    if (agent.Id is null)
    {
        Console.Error.WriteLine("hub-bridge needs --agent <app/account>, e.g. --agent copilot-vscode/gusarov (letters, digits and dashes).");
        return 1;
    }

    var bridgeConfig = AttentionMcp.Core.Hub.HubConfig.Load();
    if (bridgeConfig is null || !File.Exists(bridgeConfig.AgentToken.Path))
    {
        Console.Error.WriteLine("hub-bridge needs hub mode on this PC: run AttentionMcp.Server hub-token and install-claude-code --hub first.");
        return 1;
    }

    var bridgeBuilder = Host.CreateApplicationBuilder(args);
    bridgeBuilder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
    bridgeBuilder.Logging.SetMinimumLevel(LogLevel.Warning);
    bridgeBuilder.Services.AddSingleton(sp => new HubBridge(bridgeConfig, agent, sp.GetRequiredService<ILoggerFactory>()));
    bridgeBuilder.Services
        .AddMcpServer(o =>
        {
            o.ServerInfo = new() { Name = "attention", Version = AppVersion.Current.Number };
            o.ServerInstructions = HubBridge.Instructions;
        })
        .WithStdioServerTransport()
        .WithListToolsHandler((context, ct) => context.Services!.GetRequiredService<HubBridge>().ListToolsAsync(context.Params, ct))
        .WithCallToolHandler((context, ct) => context.Services!.GetRequiredService<HubBridge>().CallToolAsync(context.Params, ct));

    await bridgeBuilder.Build().RunAsync();
    return 0;
}

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.AddSingleton(client);
builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = new() { Name = "attention", Version = AppVersion.Current.Number };
        o.ServerInstructions =
            "Desktop attention channel to the human user. Use 'notify' to report noteworthy events, " +
            "'ask' / 'ask_async' when you need a decision, and 'attract_attention' only when you are blocked " +
            "and the user appears to be away. Keep titles short and messages skimmable. " +
            "Calls are rate-limited per session by a loop guard: a misbehaving session's calls are held (slowed down) " +
            "and then fail with 'rate_limited'. On that error, stop calling attention tools and report in chat.";
    })
    .WithStdioServerTransport()
    .WithTools<AttentionTools>();

await builder.Build().RunAsync();
return 0;

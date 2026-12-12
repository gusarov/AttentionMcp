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
            AttentionMcp.Core.Hub.AgentIdentity.FromEnvironment())
        : null;
    return await new CommandLine(client, serializer, hub).RunAsync(args, cts.Token);
}

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.AddSingleton(client);
builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = new() { Name = "attention", Version = "1.0.0" };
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

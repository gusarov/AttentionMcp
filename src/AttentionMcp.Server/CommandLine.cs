using System.Text;
using AttentionMcp.Core;
using AttentionMcp.Core.Hub;

namespace AttentionMcp.Server;

/// <summary>
/// Command-line front end for scripts and hooks, e.g.
///   AttentionMcp.Server.exe notify --title "Build done" --message "All green" --level success
///   AttentionMcp.Server.exe ask --title "Deploy?" --message "Ship to staging?" --option Yes --option No --timeout 300
/// </summary>
public sealed class CommandLine
{
    public const string WaitMailVerb = "wait-mail";

    public static readonly string[] Verbs = ["notify", "ask", "cancel", "list", "ping", "version", "--version", "wake", "stop-host", "claude-hook", ClaudeCodeCommands.HubHeadersVerb, "hub-token", WaitMailVerb, "install-claude-code", "uninstall-claude-code", "install-copilot", "uninstall-copilot", "help", "--help", "-h"];

    private readonly AttentionClient _client;
    private readonly IpcSerializer _serializer;
    private readonly HubClient? _hub;

    /// <param name="hub">When set, notify / ask / cancel / list go to the Attention Hub instead of the local host.</param>
    public CommandLine(AttentionClient client, IpcSerializer serializer, HubClient? hub = null)
    {
        _client = client;
        _serializer = serializer;
        _hub = hub;
    }

    /// <summary>What a babysitter session runs for a PUSH request: the same resume the desktop app can do itself.</summary>
    private static async Task<int> WakeAsync(Dictionary<string, List<string>> options, CancellationToken cancellationToken)
    {
        var id = options.TryGetValue("id", out var ids) ? ids.FirstOrDefault() : null;
        if (HarnessSessions.FromPushId(id, Environment.MachineName) is not { } target)
        {
            Console.Error.WriteLine("wake needs --id codex_<thread id> or --id copilot_<session id>, as a PUSH message gives it.");
            return 1;
        }

        var waker = new DirectWaker(() => new DirectWakeSettings { Codex = true, Copilot = true });
        if (waker.CommandFor(target) is null)
        {
            Console.Error.WriteLine($"The {target.Harness} program was not found on this PC.");
            return 1;
        }

        var woken = await waker.WakeAsync(target, cancellationToken);
        Console.WriteLine(woken ? $"woken {target.PushId}" : $"not woken {target.PushId}: the run failed; the session may be open in another window or process");
        return woken ? 0 : 2;
    }

    /// <summary>The hub version of notify / ask / cancel / list; null for other verbs.</summary>
    private async Task<int?> RunOnHubAsync(HubClient hub, string verb, Dictionary<string, List<string>> options, CancellationToken cancellationToken)
    {
        switch (verb)
        {
            case "notify":
                Console.WriteLine((await hub.CreateAsync(ToHub(BuildRequest(AttentionKind.Notify, options, "info")), cancellationToken)).Id);
                return 0;

            case "ask":
                var item = await hub.CreateAsync(ToHub(BuildRequest(AttentionKind.Ask, options, "warning")), cancellationToken);
                while (item.Status == AttentionStatus.Pending)
                {
                    await Task.Delay(HubPollInterval, cancellationToken);
                    item = await hub.GetAsync(item.Id, cancellationToken) ?? throw new InvalidOperationException($"The hub no longer knows item {item.Id}.");
                }

                Console.WriteLine(_serializer.Serialize(item));
                return item.Status == AttentionStatus.Answered ? 0 : 2;

            case "cancel":
                var id = Single(options, "id") ?? throw new ArgumentException("--id is required.");
                await hub.CancelAsync(id, Single(options, "reason"), "agent", cancellationToken);
                Console.WriteLine(_serializer.Serialize(await hub.GetAsync(id, cancellationToken)));
                return 0;

            case "list":
                Console.WriteLine(_serializer.Serialize(await hub.ListAsync(options.ContainsKey("pending"), cancellationToken)));
                return 0;

            case WaitMailVerb:
                var scope = Single(options, "scope") ?? "agent";
                if (scope is not ("agent" or "all"))
                {
                    throw new ArgumentException("--scope must be agent or all.");
                }

                TimeSpan? timeout = Single(options, "timeout") is { } seconds
                    ? TimeSpan.FromSeconds(int.Parse(seconds, System.Globalization.CultureInfo.InvariantCulture))
                    : null;
                // With a local host, the session waits on the host's hub stream; without one it long-polls the hub.
                var agentKey = HostMailSignal.AgentKey(Environment.MachineName, AgentIdentity.FromEnvironment());
                var signal = agentKey is null ? null : new HostMailSignal(_client, agentKey, HostStopMarker.ForCurrentUser());
                var waiter = new AgentMailWaiter(hub, TimeProvider.System, signal);
                if (!options.ContainsKey("hook"))
                {
                    await waiter.WaitAsync(Console.Out, scope == "agent", timeout, cancellationToken);
                    return 0;
                }

                // Run by the asyncRewake Stop hook: the hook JSON arrives on stdin, and mail goes to stderr for Claude Code.
                using (var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)))
                {
                    var session = MailWakeHook.SessionId(await stdin.ReadToEndAsync(cancellationToken), Environment.GetEnvironmentVariable(AgentIdentity.ClaudeCodeSessionVariable))
                        ?? throw new InvalidOperationException("wait-mail --hook needs a Claude Code session id (the Stop hook's session_id).");
                    return await new MailWakeHook(MailWakeHook.DefaultStateDirectory, TimeProvider.System).RunAsync(
                        session,
                        Console.Error,
                        (writer, ct) => waiter.WaitAsync(writer, scope == "agent", timeout, ct, quietTimeout: true),
                        (resumeAt, ct) => hub.CreateAsync(
                            new HubCreateRequest
                            {
                                Kind = HubItemKind.Notify,
                                Title = "Agent mail wake limit reached",
                                Message = $"Session `{agentKey ?? session}` was woken by mail {MailWakeHook.MaxWakesPerHour} times in the last hour, " +
                                    $"so new mail no longer wakes it until **{resumeAt.ToLocalTime():HH:mm}**. The mail waits unread; " +
                                    "the session still reads it with `check_inbox` or on its next turn. Two agents may be replying to each other.",
                                Level = AttentionLevel.Warning,
                                Source = "agent mail",
                            },
                            ct),
                        cancellationToken);
                }

            default:
                return null;
        }
    }

    private static readonly TimeSpan HubPollInterval = TimeSpan.FromSeconds(2);

    private static HubCreateRequest ToHub(AttentionRequest request) => new()
    {
        Kind = request.Kind == AttentionKind.Ask ? HubItemKind.Ask : HubItemKind.Notify,
        Title = request.Title,
        Message = request.Message,
        Level = request.Level,
        Options = request.Options,
        Recommended = request.Recommended,
        OptionReasons = request.OptionReasons,
        AllowFreeText = request.AllowFreeText,
        TimeoutSeconds = request.TimeoutSeconds,
        AutoSelectRecommended = request.DefaultOption is not null && request.Recommended.Contains(request.DefaultOption),
        DefaultOption = request.DefaultOption,
        Source = request.Source,
    };

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        var verb = args[0].ToLowerInvariant();
        if (verb == ClaudeCodeSettings.HookVerb)
        {
            // Hook payloads are UTF-8 regardless of the console code page.
            using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            return await new ClaudeCodeCommands(_client).RunHookAsync(stdin, Console.Out, Console.Error, cancellationToken);
        }

        if (verb == ClaudeCodeCommands.HubHeadersVerb)
        {
            return ClaudeCodeCommands.PrintHubHeaders(Console.Out, Console.Error);
        }

        var options = ParseOptions(args.Skip(1).ToArray());
        try
        {
            if (_hub is not null && await RunOnHubAsync(_hub, verb, options, cancellationToken) is { } hubExit)
            {
                return hubExit;
            }

            switch (verb)
            {
                case "notify":
                    var notified = await Submit(BuildRequest(AttentionKind.Notify, options, "info"), cancellationToken);
                    Console.WriteLine(notified.RequestId);
                    return 0;

                case "ask":
                    var asked = await Submit(BuildRequest(AttentionKind.Ask, options, "warning"), cancellationToken);
                    AttentionResponse response;
                    do
                    {
                        response = Require(await _client.WaitAsync(asked.RequestId, 30, cancellationToken)).Response!;
                    }
                    while (response.Status == AttentionStatus.Pending);

                    Console.WriteLine(_serializer.Serialize(response));
                    return response.Status == AttentionStatus.Answered ? 0 : 2;

                case "cancel":
                    var id = options.TryGetValue("id", out var ids) ? ids.LastOrDefault() : null;
                    var cancelled = Require(await _client.CancelAsync(id ?? throw new ArgumentException("--id is required."), Single(options, "reason"), cancellationToken));
                    Console.WriteLine(_serializer.Serialize(cancelled.Response));
                    return 0;

                case "list":
                    var list = Require(await _client.ListAsync(options.ContainsKey("pending"), cancellationToken));
                    Console.WriteLine(_serializer.Serialize(list.Records));
                    return 0;

                case "ping":
                    Require(await _client.PingAsync(launchIfMissing: options.ContainsKey("start"), cancellationToken));
                    Console.WriteLine("pong");
                    return 0;

                case "wake":
                    return await WakeAsync(options, cancellationToken);

                case "version":
                case "--version":
                    Console.WriteLine(AppVersion.Current.Display);
                    return 0;

                case "hub-token":
                    return IssueHubTokens(options);

                case WaitMailVerb:
                    throw new InvalidOperationException("wait-mail needs hub mode (install-claude-code --hub --hub-url URL); agent mail lives on the hub.");

                case "install-claude-code":
                    return await new ClaudeCodeCommands(_client).InstallAsync(options, cancellationToken);

                case "uninstall-claude-code":
                    return await new ClaudeCodeCommands(_client).UninstallAsync(options, cancellationToken);

                case "install-copilot":
                    return new CopilotCommands().Install(options);

                case "uninstall-copilot":
                    return new CopilotCommands().Uninstall(options);

                case "stop-host":
                    try
                    {
                        Require(await _client.ShutdownAsync(cancellationToken));
                    }
                    catch (AttentionHostUnavailableException)
                    {
                        Console.WriteLine("Host is not running.");
                    }

                    return 0;

                default:
                    PrintHelp();
                    return verb is "help" or "--help" or "-h" ? 0 : 1;
            }
        }
        catch (Exception ex) when (ex is AttentionHostUnavailableException or HubException or ArgumentException or InvalidOperationException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    /// <summary>Creates this machine's hub tokens where missing and prints what the hub's admin registers.</summary>
    private static int IssueHubTokens(Dictionary<string, List<string>> options)
    {
        var config = HubConfig.Parse(Single(options, "hub-url")) is { } url
            ? new HubConfig(url)
            : HubConfig.Load() ?? throw new ArgumentException("--hub-url <https://your-hub/> is required.");

        var issuer = new HubTokenIssuer();
        var tokens = issuer.Ensure(config, Environment.MachineName).ToList();
        if (options.ContainsKey("admin"))
        {
            // The owner's PC only: this token opens the hub's admin API (every message, limits, manual actions).
            tokens.Add(issuer.EnsureAdmin(config, Environment.MachineName));
        }

        foreach (var token in tokens)
        {
            Console.Error.WriteLine($"{(token.Created ? "Created" : "Kept existing")} {token.Path}");
        }

        foreach (var token in tokens)
        {
            Console.WriteLine($"{token.Label} {token.Sha256}");
        }

        Console.Error.WriteLine(
            $"""

            Send the lines above to the admin of {config.Url}. They hold no secret: the tokens stay in the files.
            Once the admin confirms, finish with:
              AttentionMcp.Server install-claude-code --hub --hub-url {config.Url}
            """);
        return 0;
    }

    private async Task<AttentionResponse> Submit(AttentionRequest request, CancellationToken cancellationToken) =>
        Require(await _client.SubmitAsync(request, cancellationToken)).Response!;

    private static IpcReply Require(IpcReply reply) =>
        reply.Ok ? reply : throw new InvalidOperationException(reply.Error);

    private static string? Single(Dictionary<string, List<string>> options, string key) =>
        options.TryGetValue(key, out var values) ? values.LastOrDefault() : null;

    private static AttentionRequest BuildRequest(AttentionKind kind, Dictionary<string, List<string>> options, string defaultLevel)
    {
        string? Single(string key) => options.TryGetValue(key, out var values) ? values.LastOrDefault() : null;

        var title = Single("title") ?? throw new ArgumentException("--title is required.");
        var levelText = Single("level") ?? defaultLevel;
        if (!Enum.TryParse<AttentionLevel>(levelText, true, out var level))
        {
            throw new ArgumentException($"Unknown level '{levelText}'.");
        }

        var choices = options.TryGetValue("option", out var opts) ? opts : [];
        var message = (Single("message") ?? "").Replace("\\n", "\n");
        var source = Single("source") ?? "cli · " + Path.GetFileName(Environment.CurrentDirectory);
        var timeoutSeconds = int.TryParse(Single("timeout"), out var timeout) ? timeout : 0;

        if (kind == AttentionKind.Ask)
        {
            var reasons = (options.TryGetValue("reason", out var r) ? r : [])
                .Select(entry => entry.Split('=', 2))
                .ToDictionary(
                    parts => parts.Length == 2 ? parts[0] : throw new ArgumentException("--reason must look like \"Option=why\"."),
                    parts => parts[1]);

            return new AskRequestFactory().Create(new AskSpec
            {
                Title = title,
                Message = message,
                Options = choices,
                Recommended = options.TryGetValue("recommend", out var rec) ? rec : [],
                OptionReasons = reasons,
                AllowFreeText = options.ContainsKey("free-text"),
                AutoSelectRecommended = options.ContainsKey("auto-select"),
                DefaultOption = Single("default"),
                TimeoutSeconds = timeoutSeconds,
                Level = level,
                Source = source,
                Session = "cli · " + Path.GetFileName(Environment.CurrentDirectory),
            }) with { Sound = !options.ContainsKey("silent"), Origin = new OriginProvider().For("terminal") };
        }

        return new AttentionRequest
        {
            Kind = kind,
            Title = title,
            Message = message,
            Level = level,
            TimeoutSeconds = timeoutSeconds,
            Source = source,
            Session = "cli · " + Path.GetFileName(Environment.CurrentDirectory),
            Sound = !options.ContainsKey("silent"),
            Origin = new OriginProvider().For("terminal"),
        };
    }

    private static Dictionary<string, List<string>> ParseOptions(string[] args)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Unexpected argument '{args[i]}'.");
            }

            var key = args[i][2..];
            var hasValue = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal);
            if (!result.TryGetValue(key, out var values))
            {
                result[key] = values = [];
            }

            if (hasValue)
            {
                values.Add(args[++i]);
            }
        }

        return result;
    }

    private static void PrintHelp() => Console.WriteLine(
        """
        AttentionMcp.Server            run as an MCP stdio server (no arguments)
        AttentionMcp.Server notify --title T [--message M] [--level info|success|warning|urgent] [--source S] [--silent]
        AttentionMcp.Server ask    --title T [--message M] [--option A --option B ...] [--free-text]
                                   [--recommend A] [--reason "A=why"] [--auto-select]
                                   [--default A] [--timeout SECONDS] [--level L] [--source S]
                                   prints the response JSON; exit code 0 = answered, 2 = otherwise
                                   in hub mode (a hub URL set by install-claude-code --hub, and ~/.pat/<hub host>@attention),
                                   notify / ask / cancel / list go to the hub; otherwise to the local host
        AttentionMcp.Server cancel --id ID [--reason R]
        AttentionMcp.Server list   [--pending]
        AttentionMcp.Server ping   [--start]
        AttentionMcp.Server wake   --id codex_<thread id> | copilot_<session id>
                                   resumes that Codex or Copilot CLI session with a fixed prompt to read its hub mail;
                                   for a babysitter session, which gets the id in a PUSH message. Exit code 0 = woken
        AttentionMcp.Server version                      prints this build's version, e.g. 1.0.46 (5c62472)
        AttentionMcp.Server stop-host
        AttentionMcp.Server install-claude-code [--hub [--hub-url URL]] [--hooks [--no-permissions] [--no-stop]] [--wake] [--no-instructions] [--no-mcp] [--settings PATH] [--dry-run]
                                   adds usage guidance to ~/.claude/CLAUDE.md and registers the MCP server with Claude Code:
                                   the local stdio server (default), or with --hub an Attention Hub (--hub-url is needed the first
                                   time and is saved; headers come from hub-headers). --local switches back to local mode
                                   Hooks (permission popups, turn end, idle) are installed only with --hooks, and removed otherwise
                                   --wake (hub mode): a Stop hook that wakes an idle session when its agent mail arrives
        AttentionMcp.Server hub-token --hub-url URL [--admin]
                                   creates this PC's hub tokens (~/.pat/<hub host>@attention and @attention-notifier) where
                                   missing, never overwriting, and prints only "<label> <sha256>" lines for the hub's admin
                                   --admin (the hub owner's PC only): also the admin token, for the tray's "Hub admin" window
        AttentionMcp.Server wait-mail [--scope agent|all] [--timeout SECONDS] [--hook]
                                   hub mode: waits for this agent's mail, prints it, marks it read and exits (prints "no mail" on
                                   timeout; default: wait until mail arrives). Run it as a background task to be woken by mail.
                                   --scope all also takes mail addressed to this whole machine
                                   --hook: the Stop hook install-claude-code --wake adds (mail to stderr, exit code 2 wakes Claude)
        AttentionMcp.Server hub-headers   headersHelper for the hub: prints the token, this PC and the agent identity
        AttentionMcp.Server uninstall-claude-code [--no-mcp] [--settings PATH]
        AttentionMcp.Server install-copilot [--account NAME] [--apps cli,vscode,vs] [--dry-run]
                                   hub mode: registers hub-bridge as the attention MCP server in Copilot CLI, VS Code and
                                   Visual Studio, each its own agent: copilot-cli/<account>, copilot-vscode/<account>,
                                   copilot-vs/<account> (account: --account, else Copilot CLI's login)
        AttentionMcp.Server uninstall-copilot [--apps cli,vscode,vs]
        AttentionMcp.Server hub-bridge --agent APP/ACCOUNT
                                   stdio MCP server forwarding every hub tool, with this PC's hub token (for MCP clients
                                   without a headers helper)
        AttentionMcp.Server claude-hook   Claude Code hook handler (reads the hook JSON on stdin)
        """);
}

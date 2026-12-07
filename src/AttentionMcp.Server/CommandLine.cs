using AttentionMcp.Core;

namespace AttentionMcp.Server;

/// <summary>
/// Command-line front end for scripts and hooks, e.g.
///   AttentionMcp.Server.exe notify --title "Build done" --message "All green" --level success
///   AttentionMcp.Server.exe ask --title "Deploy?" --message "Ship to test2?" --option Yes --option No --timeout 300
/// </summary>
public sealed class CommandLine
{
    public static readonly string[] Verbs = ["notify", "ask", "cancel", "list", "ping", "stop-host", "help", "--help", "-h"];

    private readonly AttentionClient _client;
    private readonly IpcSerializer _serializer;

    public CommandLine(AttentionClient client, IpcSerializer serializer)
    {
        _client = client;
        _serializer = serializer;
    }

    public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
    {
        var verb = args[0].ToLowerInvariant();
        var options = ParseOptions(args.Skip(1).ToArray());
        try
        {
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
        catch (Exception ex) when (ex is AttentionHostUnavailableException or ArgumentException or InvalidOperationException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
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
        return new AttentionRequest
        {
            Kind = kind,
            Title = title,
            Message = (Single("message") ?? "").Replace("\\n", "\n"),
            Level = level,
            Options = choices,
            AllowFreeText = options.ContainsKey("free-text") || (kind == AttentionKind.Ask && choices.Count == 0),
            DefaultOption = Single("default"),
            TimeoutSeconds = int.TryParse(Single("timeout"), out var timeout) ? timeout : 0,
            Source = Single("source") ?? "cli · " + Path.GetFileName(Environment.CurrentDirectory),
            Sound = !options.ContainsKey("silent"),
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
                                   [--default A] [--timeout SECONDS] [--level L] [--source S]
                                   prints the response JSON; exit code 0 = answered, 2 = otherwise
        AttentionMcp.Server cancel --id ID [--reason R]
        AttentionMcp.Server list   [--pending]
        AttentionMcp.Server ping   [--start]
        AttentionMcp.Server stop-host
        """);
}

using System.ComponentModel;
using System.Diagnostics;
using AttentionMcp.Core;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace AttentionMcp.Server;

public sealed record AttentionToolResult(
    string RequestId,
    string Status,
    string? Choice = null,
    string? Text = null,
    string? Channel = null,
    DateTimeOffset? RespondedAt = null,
    string? Hint = null);

public sealed record AttentionListItem(
    string RequestId,
    string Kind,
    string Title,
    string Source,
    string Status,
    DateTimeOffset CreatedAt,
    string? Choice,
    string? Text);

[McpServerToolType]
public sealed class AttentionTools
{
    private const string MessageDescription =
        "Body text. Supports light markdown: **bold**, *italic*, `code`, '- ' bullets, '# ' headings and blank-line paragraphs.";

    private const string SourceDescription =
        "Short label of who is asking, e.g. the repository or session name. Defaults to the MCP client name and working folder.";

    private static readonly TimeSpan WaitChunk = TimeSpan.FromSeconds(20);

    private static readonly AskRequestFactory AskFactory = new();

    private static readonly OriginProvider Origins = new();

    private const string OptionsDescription =
        "Choices rendered as buttons, e.g. [\"Approve\", \"Reject\"]. Without 'recommended', the first is the primary button.";

    private const string RecommendedDescription =
        "Options you recommend (must match 'options'). Shown with a star and highlighted as primary buttons.";

    private const string ReasonsDescription =
        "Optional short reason per option, keyed by option text, e.g. {\"Approve\": \"tests are green\"}. Listed under the message.";

    private const string AutoSelectDescription =
        "When timeoutSeconds elapses, pick the first 'recommended' option (status timed_out, choice set) instead of reporting no choice.";

    private readonly AttentionClient _client;

    public AttentionTools(AttentionClient client)
    {
        _client = client;
    }

    [McpServerTool(Name = "notify", Title = "Notify the user", OpenWorld = false, Destructive = false)]
    [Description(
        "Show the user a desktop notification about something that happened (task finished, build failed, " +
        "something noteworthy). Non-blocking: returns immediately. Use 'ask' instead when you need a decision.")]
    public async Task<AttentionToolResult> Notify(
        McpServer server,
        [Description("Short headline.")] string title,
        [Description(MessageDescription)] string message,
        [Description("info | success | warning | urgent. Urgent grabs focus and bypasses Do Not Disturb.")] string level = "info",
        [Description(SourceDescription)] string? source = null,
        [Description("Play a sound.")] bool sound = true,
        CancellationToken cancellationToken = default)
    {
        var request = new AttentionRequest
        {
            Kind = AttentionKind.Notify,
            Title = title,
            Message = message,
            Level = ParseLevel(level),
            Source = ResolveSource(server, source),
            Session = SessionKey(server),
            Origin = Origins.For(server.ClientInfo?.Name ?? "agent"),
            Sound = sound,
        };

        var response = await SubmitAsync(request, cancellationToken);
        return ToResult(response, "Notification shown; status stays pending until the user reads it. Nothing to wait for.");
    }

    [McpServerTool(Name = "ask", Title = "Ask the user for a decision", OpenWorld = false, Destructive = false)]
    [Description(
        "Show the user a popup that requires a decision and BLOCK until they answer, dismiss it, or it times out. " +
        "Offer concrete choices via 'options' and/or allow a free-text reply. Returns status " +
        "(answered | dismissed | timed_out | cancelled), the chosen option and any typed text. " +
        "For long waits prefer 'ask_async' + 'get_response' so you can keep working.")]
    public async Task<AttentionToolResult> Ask(
        McpServer server,
        IProgress<ProgressNotificationValue> progress,
        [Description("Short question headline.")] string title,
        [Description(MessageDescription)] string message,
        [Description(OptionsDescription)] string[]? options = null,
        [Description(RecommendedDescription)] string[]? recommended = null,
        [Description(ReasonsDescription)] Dictionary<string, string>? optionReasons = null,
        [Description("Let the user type a reply. Implied when no options are given.")] bool allowFreeText = false,
        [Description(AutoSelectDescription)] bool autoSelectRecommended = false,
        [Description("Option reported when the request times out. Overrides autoSelectRecommended.")] string? defaultOption = null,
        [Description("Seconds before giving up (0 = wait forever). Default 30 minutes.")] int timeoutSeconds = 1800,
        [Description("info | success | warning | urgent.")] string level = "warning",
        [Description(SourceDescription)] string? source = null,
        CancellationToken cancellationToken = default)
    {
        var request = BuildAsk(server, title, message, options, recommended, optionReasons, allowFreeText, autoSelectRecommended, defaultOption, timeoutSeconds, level, source);
        var submitted = await SubmitAsync(request, cancellationToken);
        var final = await WaitUntilResolvedAsync(submitted.RequestId, null, progress, cancellationToken);
        return ToResult(final);
    }

    [McpServerTool(Name = "ask_async", Title = "Ask the user without blocking", OpenWorld = false, Destructive = false)]
    [Description(
        "Same as 'ask' but returns immediately with a request_id. Poll or block with 'get_response' later, " +
        "and 'cancel_request' it if the decision is no longer needed.")]
    public async Task<AttentionToolResult> AskAsync(
        McpServer server,
        [Description("Short question headline.")] string title,
        [Description(MessageDescription)] string message,
        [Description(OptionsDescription)] string[]? options = null,
        [Description(RecommendedDescription)] string[]? recommended = null,
        [Description(ReasonsDescription)] Dictionary<string, string>? optionReasons = null,
        [Description("Let the user type a reply. Implied when no options are given.")] bool allowFreeText = false,
        [Description(AutoSelectDescription)] bool autoSelectRecommended = false,
        [Description("Option reported when the request times out. Overrides autoSelectRecommended.")] string? defaultOption = null,
        [Description("Seconds before giving up (0 = never). Default 2 hours.")] int timeoutSeconds = 7200,
        [Description("info | success | warning | urgent.")] string level = "warning",
        [Description(SourceDescription)] string? source = null,
        CancellationToken cancellationToken = default)
    {
        var request = BuildAsk(server, title, message, options, recommended, optionReasons, allowFreeText, autoSelectRecommended, defaultOption, timeoutSeconds, level, source);
        var submitted = await SubmitAsync(request, cancellationToken);
        return ToResult(submitted, "Call get_response with this request_id to collect the answer.");
    }

    [McpServerTool(Name = "get_response", Title = "Get the user's response", ReadOnly = true, OpenWorld = false)]
    [Description(
        "Get the current status of a request created by ask_async/attract_attention. " +
        "With wait_seconds > 0, blocks up to that long for the user to respond.")]
    public async Task<AttentionToolResult> GetResponse(
        IProgress<ProgressNotificationValue> progress,
        [Description("Request id returned earlier.")] string requestId,
        [Description("Max seconds to block waiting for an answer (0 = return immediately).")] int waitSeconds = 0,
        CancellationToken cancellationToken = default)
    {
        var response = waitSeconds <= 0
            ? Unwrap(await Call(() => _client.WaitAsync(requestId, 0, cancellationToken)))
            : await WaitUntilResolvedAsync(requestId, TimeSpan.FromSeconds(waitSeconds), progress, cancellationToken, cancelOnAbort: false);
        return ToResult(response);
    }

    [McpServerTool(Name = "cancel_request", Title = "Withdraw a pending request", OpenWorld = false, Idempotent = true)]
    [Description("Withdraw a pending ask/attention request (e.g. the decision is no longer needed). Closes its popup.")]
    public async Task<AttentionToolResult> CancelRequest(
        [Description("Request id to cancel.")] string requestId,
        [Description("Optional reason shown in the history.")] string? reason = null,
        CancellationToken cancellationToken = default)
    {
        var reply = await Call(() => _client.CancelAsync(requestId, reason, cancellationToken));
        return ToResult(Unwrap(reply));
    }

    [McpServerTool(Name = "list_requests", Title = "List notification history", ReadOnly = true, OpenWorld = false)]
    [Description("List recent notifications and questions with their status, newest first.")]
    public async Task<IReadOnlyList<AttentionListItem>> ListRequests(
        [Description("Only requests still awaiting the user.")] bool pendingOnly = true,
        [Description("Maximum number of items.")] int limit = 20,
        CancellationToken cancellationToken = default)
    {
        var reply = await Call(() => _client.ListAsync(pendingOnly, cancellationToken));
        return (reply.Records ?? [])
            .Take(Math.Max(1, limit))
            .Select(r => new AttentionListItem(
                r.Request.Id,
                Snake(r.Request.Kind),
                r.Request.Title,
                r.Request.Source,
                Snake(r.Response.Status),
                r.Request.CreatedAt,
                r.Response.Choice,
                r.Response.Text))
            .ToList();
    }

    [McpServerTool(Name = "attract_attention", Title = "Get the user's attention", OpenWorld = false, Destructive = false)]
    [Description(
        "Insistently get the user's attention: urgent popup that grabs focus, flashes the taskbar and repeats a sound " +
        "until acknowledged. Use sparingly, e.g. when you are blocked and the user seems away. " +
        "With wait_seconds > 0, blocks until acknowledged or the wait elapses; otherwise returns a request_id.")]
    public async Task<AttentionToolResult> AttractAttention(
        McpServer server,
        IProgress<ProgressNotificationValue> progress,
        [Description("Why you need the user, in one or two sentences.")] string reason,
        [Description("Seconds to block waiting for acknowledgement (0 = return immediately).")] int waitSeconds = 0,
        [Description(SourceDescription)] string? source = null,
        CancellationToken cancellationToken = default)
    {
        var request = new AttentionRequest
        {
            Kind = AttentionKind.Ask,
            Title = "Your attention is needed",
            Message = reason,
            Level = AttentionLevel.Urgent,
            Options = ["I'm here"],
            AllowFreeText = true,
            FreeTextPlaceholder = "Optional message back…",
            Source = ResolveSource(server, source),
            Session = SessionKey(server),
            Origin = Origins.For(server.ClientInfo?.Name ?? "agent"),
            Persistent = true,
        };

        var submitted = await SubmitAsync(request, cancellationToken);
        if (waitSeconds <= 0)
        {
            return ToResult(submitted, "Call get_response with this request_id to see whether the user acknowledged.");
        }

        var final = await WaitUntilResolvedAsync(
            submitted.RequestId, TimeSpan.FromSeconds(waitSeconds), progress, cancellationToken, cancelOnAbort: false);
        return ToResult(final);
    }

    private static AttentionRequest BuildAsk(
        McpServer server,
        string title,
        string message,
        string[]? options,
        string[]? recommended,
        Dictionary<string, string>? optionReasons,
        bool allowFreeText,
        bool autoSelectRecommended,
        string? defaultOption,
        int timeoutSeconds,
        string level,
        string? source)
    {
        try
        {
            return AskFactory.Create(new AskSpec
            {
                Title = title,
                Message = message,
                Options = options,
                Recommended = recommended,
                OptionReasons = optionReasons,
                AllowFreeText = allowFreeText,
                AutoSelectRecommended = autoSelectRecommended,
                DefaultOption = defaultOption,
                TimeoutSeconds = timeoutSeconds,
                Level = ParseLevel(level),
                Source = ResolveSource(server, source),
                Session = SessionKey(server),
            }) with { Origin = Origins.For(server.ClientInfo?.Name ?? "agent") };
        }
        catch (ArgumentException ex)
        {
            throw new McpException(ex.Message, ex);
        }
    }

    private async Task<AttentionResponse> SubmitAsync(AttentionRequest request, CancellationToken cancellationToken) =>
        Unwrap(await Call(() => _client.SubmitAsync(request, cancellationToken)));

    private async Task<AttentionResponse> WaitUntilResolvedAsync(
        string requestId,
        TimeSpan? maxWait,
        IProgress<ProgressNotificationValue> progress,
        CancellationToken cancellationToken,
        bool cancelOnAbort = true)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                var chunk = maxWait is { } limit ? Min(WaitChunk, limit - stopwatch.Elapsed) : WaitChunk;
                var response = Unwrap(await Call(() => _client.WaitAsync(requestId, (int)Math.Ceiling(chunk.TotalSeconds), cancellationToken)));
                if (response.Status != AttentionStatus.Pending || (maxWait is { } max && stopwatch.Elapsed >= max))
                {
                    return response;
                }

                progress.Report(new ProgressNotificationValue
                {
                    Progress = (float)stopwatch.Elapsed.TotalSeconds,
                    Message = $"Waiting for the user to respond ({stopwatch.Elapsed:mm\\:ss})…",
                });
            }
        }
        catch (OperationCanceledException) when (cancelOnAbort && cancellationToken.IsCancellationRequested)
        {
            try
            {
                await _client.CancelAsync(requestId, "The agent stopped waiting.", CancellationToken.None);
            }
            catch (AttentionHostUnavailableException)
            {
            }

            throw;
        }
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static async Task<IpcReply> Call(Func<Task<IpcReply>> call)
    {
        try
        {
            var reply = await call();
            return reply.Ok ? reply : throw new McpException(reply.Error ?? "Attention host reported an error.");
        }
        catch (AttentionHostUnavailableException ex)
        {
            throw new McpException(ex.Message, ex);
        }
    }

    private static AttentionResponse Unwrap(IpcReply reply) =>
        reply.Response ?? throw new McpException("Attention host returned no response.");

    private static AttentionLevel ParseLevel(string level) =>
        Enum.TryParse<AttentionLevel>(level, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : throw new McpException($"Unknown level '{level}'. Use info, success, warning or urgent.");

    /// <summary>Identifies this MCP connection for the loop guard; unlike source it is not agent-controlled.</summary>
    private static string SessionKey(McpServer server) =>
        $"{server.ClientInfo?.Name ?? "agent"} · {Path.GetFileName(Environment.CurrentDirectory.TrimEnd(Path.DirectorySeparatorChar))} · pid {Environment.ProcessId}";

    private static string ResolveSource(McpServer server, string? source)
    {
        if (!string.IsNullOrWhiteSpace(source))
        {
            return source.Trim();
        }

        var client = server.ClientInfo?.Name ?? "agent";
        var folder = Path.GetFileName(Environment.CurrentDirectory.TrimEnd(Path.DirectorySeparatorChar));
        return string.IsNullOrEmpty(folder) ? client : $"{client} · {folder}";
    }

    private static AttentionToolResult ToResult(AttentionResponse response, string? hint = null) =>
        new(response.RequestId, Snake(response.Status), response.Choice, response.Text, response.Channel, response.RespondedAt, hint);

    private static string Snake<T>(T value) where T : struct, Enum =>
        System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());
}

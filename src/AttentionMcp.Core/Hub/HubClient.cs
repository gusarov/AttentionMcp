using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AttentionMcp.Core.Hub;

/// <summary>A hub call failed. The message never contains the token.</summary>
public sealed class HubException : Exception
{
    public HubException(string message, HttpStatusCode? status = null, Exception? inner = null)
        : base(message, inner)
    {
        Status = status;
    }

    public HttpStatusCode? Status { get; }
}

/// <summary>What a hub call says about the agent it is made as.</summary>
public enum HubCallRole
{
    /// <summary>The agent itself, calling as usual.</summary>
    Agent,

    /// <summary>The agent's mail waiter: the hub counts the agent as listening for mail.</summary>
    Listener,

    /// <summary>Someone else looking into the agent's inbox (the desktop app): the hub must not count the agent as seen.</summary>
    Observer,
}

/// <summary>Reads the bearer token from its file on every use, so a rotated token is picked up without a restart.</summary>
public sealed class HubToken
{
    public HubToken(string path)
    {
        Path = path;
    }

    public string Path { get; }

    /// <exception cref="HubException">The file is missing, unreadable or empty.</exception>
    public string Read()
    {
        string token;
        try
        {
            token = File.ReadAllText(Path).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new HubException($"Cannot read the hub token at {Path}.", inner: ex);
        }

        return token.Length > 0 ? token : throw new HubException($"The hub token file {Path} is empty.");
    }
}

/// <summary>REST and SSE client of the Attention Hub (qServer docs/attention-hub.md); every path is under /api/attention.</summary>
public sealed class HubClient
{
    private readonly HttpClient _http;
    private readonly Uri _baseUrl;
    private readonly HubToken _token;
    private readonly JsonSerializerOptions _json;
    private readonly SseReader _sse = new();
    private readonly AgentIdentity _agent;
    private readonly HubCallRole _role;

    /// <param name="agent">
    /// Sent so the hub files this client under the same agent key as the session's own MCP calls (agent mail).
    /// </param>
    public const string ListeningHeader = "X-Attention-Listening";
    public const string ObserverHeader = "X-Attention-Observer";

    public HubClient(HttpClient http, Uri baseUrl, HubToken token, IpcSerializer serializer, AgentIdentity? agent = null, HubCallRole role = HubCallRole.Agent)
    {
        _role = role;
        _http = http;
        _baseUrl = baseUrl;
        _token = token;
        _json = serializer.Options;
        _agent = agent ?? AgentIdentity.None;
    }

    /// <summary>
    /// Unread agent mail. Without <paramref name="peek"/> the hub marks what it returns as read; with it, nothing is marked
    /// until <see cref="AckAsync"/>. <paramref name="agentOnly"/> leaves mail addressed to the whole machine for other agents.
    /// </summary>
    public async Task<IReadOnlyList<HubMessage>> InboxAsync(int waitSeconds, bool peek, bool agentOnly, CancellationToken cancellationToken)
    {
        var query = $"waitSeconds={Math.Max(0, waitSeconds)}" + (peek ? "&peek=true" : "") + (agentOnly ? "&scope=agent" : "");
        using var response = await SendAsync(HttpMethod.Get, $"api/messages/inbox?{query}", null, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "read the inbox", cancellationToken).ConfigureAwait(false);
        try
        {
            return await response.Content.ReadFromJsonAsync<List<HubMessage>>(_json, cancellationToken).ConfigureAwait(false) ?? [];
        }
        catch (JsonException ex)
        {
            throw new HubException("The hub returned an inbox that isn't valid JSON.", response.StatusCode, ex);
        }
    }

    public async Task<HubItem> CreateAsync(HubCreateRequest request, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/attention", JsonContent.Create(request, options: _json), cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "create an item", cancellationToken).ConfigureAwait(false);
        return await ReadItemAsync(response, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The item, or null when the hub doesn't know the id.</summary>
    public async Task<HubItem?> GetAsync(string id, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"api/attention/{Uri.EscapeDataString(id)}", null, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, $"read item {id}", cancellationToken).ConfigureAwait(false);
        return await ReadItemAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<HubItem>> ListAsync(bool pendingOnly, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, pendingOnly ? "api/attention?status=pending" : "api/attention", null, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "list items", cancellationToken).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<List<HubItem>>(_json, cancellationToken).ConfigureAwait(false) ?? [];
    }

    /// <summary>Answers an item; a 409 means another surface answered first, and the result carries the winning answer.</summary>
    public async Task<HubAnswerResult> AnswerAsync(string id, HubAnswer answer, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, $"api/attention/{Uri.EscapeDataString(id)}/answer", JsonContent.Create(answer, options: _json), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            return new HubAnswerResult(false, await ReadItemAsync(response, cancellationToken).ConfigureAwait(false));
        }

        await EnsureSuccessAsync(response, $"answer item {id}", cancellationToken).ConfigureAwait(false);
        return new HubAnswerResult(true, await ReadItemAsync(response, cancellationToken).ConfigureAwait(false));
    }

    public async Task CancelAsync(string id, string? reason, string channel, CancellationToken cancellationToken)
    {
        var body = JsonContent.Create(new { reason, channel }, options: _json);
        using var response = await SendAsync(HttpMethod.Post, $"api/attention/{Uri.EscapeDataString(id)}/cancel", body, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, $"cancel item {id}", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends agent mail from this client's agent to an alias, an agent key or a machine name.</summary>
    public async Task<HubMessage> SendMessageAsync(string to, string text, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/messages", JsonContent.Create(new { to, text }, options: _json), cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, $"send a message to {to}", cancellationToken).ConfigureAwait(false);
        try
        {
            return await response.Content.ReadFromJsonAsync<HubMessage>(_json, cancellationToken).ConfigureAwait(false)
                ?? throw new HubException($"The hub returned no message ({(int)response.StatusCode}).", response.StatusCode);
        }
        catch (JsonException ex)
        {
            throw new HubException("The hub's answer to a sent message isn't valid JSON.", response.StatusCode, ex);
        }
    }

    /// <summary>The agents the hub has seen lately, with their aliases.</summary>
    public async Task<IReadOnlyList<HubAdminAgent>> AgentsAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, "api/agents", null, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "list the agents", cancellationToken).ConfigureAwait(false);
        try
        {
            return await response.Content.ReadFromJsonAsync<List<HubAdminAgent>>(_json, cancellationToken).ConfigureAwait(false) ?? [];
        }
        catch (JsonException ex)
        {
            throw new HubException("The hub returned an agent list that isn't valid JSON.", response.StatusCode, ex);
        }
    }

    /// <summary>Marks a message read; false when it was already read (409), by this agent or another.</summary>
    public async Task<bool> AckAsync(string messageId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, $"api/messages/{Uri.EscapeDataString(messageId)}/ack", null, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            return false;
        }

        await EnsureSuccessAsync(response, $"acknowledge message {messageId}", cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Tells the hub whether the user is at this PC (POST /api/attention/presence): state is active, busy or away; the machine comes
    /// from X-Attention-Machine.
    /// </summary>
    public async Task PostPresenceAsync(string state, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, "api/attention/presence", JsonContent.Create(new { state }, options: _json), cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "report presence", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// One connection to GET /api/attention/stream. It ends when the hub closes the stream; reconnecting is the caller's job
    /// (<see cref="HubSubscription"/>), passing the last sequence seen.
    /// </summary>
    public async IAsyncEnumerable<HubEvent> StreamAsync(
        long? lastSequence,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, "api/attention/stream", null);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (lastSequence is { } last)
        {
            request.Headers.Add("Last-Event-ID", last.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "open the event stream", cancellationToken).ConfigureAwait(false);
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(body);

        await foreach (var message in _sse.ReadAsync(reader, cancellationToken).ConfigureAwait(false))
        {
            if (Parse(message) is { } hubEvent)
            {
                yield return hubEvent;
            }
        }
    }

    private HubEvent? Parse(SseMessage message)
    {
        if (!Enum.TryParse<HubEventType>(message.Event, ignoreCase: true, out var type))
        {
            // Tolerable: a newer hub may add event types this notifier doesn't know; skipping them keeps the stream usable.
            System.Diagnostics.Trace.TraceInformation($"Hub stream: ignoring unknown event '{message.Event}'.");
            return null;
        }

        if (type == HubEventType.Message)
        {
            try
            {
                return JsonSerializer.Deserialize<HubMessage>(message.Data, _json) is { } mail
                    ? new HubEvent(null, type, [], mail)
                    : null;
            }
            catch (JsonException ex)
            {
                // Tolerable: a mail event is only a wake-up hint; the mail itself stays in the inbox.
                System.Diagnostics.Trace.TraceWarning($"Hub stream: skipping a message event that isn't valid JSON: {ex}");
                return null;
            }
        }

        if (!long.TryParse(message.Id, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var sequence))
        {
            throw new HubException($"Hub stream: '{message.Event}' event has no numeric id ('{message.Id}').");
        }

        try
        {
            var items = type == HubEventType.Snapshot
                ? JsonSerializer.Deserialize<List<HubItem>>(message.Data, _json) ?? []
                : [JsonSerializer.Deserialize<HubItem>(message.Data, _json) ?? throw new HubException($"Hub stream: '{message.Event}' event {sequence} has no item.")];
            return new HubEvent(sequence, type, items);
        }
        catch (JsonException ex)
        {
            throw new HubException($"Hub stream: '{message.Event}' event {sequence} is not valid item JSON.", inner: ex);
        }
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken) =>
        SendAsync(Request(method, path, content), cancellationToken);

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new HubException($"The hub at {_baseUrl} is unreachable.", inner: ex);
        }
    }

    private HttpRequestMessage Request(HttpMethod method, string path, HttpContent? content)
    {
        var request = new HttpRequestMessage(method, new Uri(_baseUrl, path)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token.Read());
        request.Headers.Add("X-Attention-Machine", Environment.MachineName);
        switch (_role)
        {
            case HubCallRole.Observer:
                // Not the agent's own program: its version would overwrite the agent's on the hub.
                request.Headers.Add(ObserverHeader, "1");
                break;
            case HubCallRole.Listener:
                request.Headers.Add(ListeningHeader, "1");
                request.Headers.Add(AppVersion.Header, AppVersion.Current.Wire);
                break;
            default:
                request.Headers.Add(AppVersion.Header, AppVersion.Current.Wire);
                break;
        }

        foreach (var (name, value) in _agent.Headers())
        {
            request.Headers.Add(name, value);
        }
        return request;
    }

    private async Task<HubItem> ReadItemAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<HubItem>(_json, cancellationToken).ConfigureAwait(false)
                ?? throw new HubException($"The hub returned no item ({(int)response.StatusCode}).", response.StatusCode);
        }
        catch (JsonException ex)
        {
            throw new HubException($"The hub returned an item that isn't valid JSON ({(int)response.StatusCode}).", response.StatusCode, ex);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string action, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (detail.Length > 300)
        {
            detail = detail[..300] + "…";
        }

        var hint = response.StatusCode == HttpStatusCode.Unauthorized ? " Check the token file." : "";
        throw new HubException($"Could not {action}: the hub answered {(int)response.StatusCode} {response.ReasonPhrase}.{hint} {detail}".TrimEnd(), response.StatusCode);
    }
}

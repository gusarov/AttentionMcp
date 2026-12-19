using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace AttentionMcp.Core.Hub;

/// <summary>
/// The hub's admin API (api/attention/admin/…), for the hub's owner: overview, every message, limit usage and manual
/// actions. It uses the admin token (~/.pat/&lt;hub host&gt;@attention-admin), which only the owner's PC holds.
/// </summary>
public sealed class HubAdminClient
{
    private const string Root = "api/attention/admin/";

    private readonly HttpClient _http;
    private readonly Uri _baseUrl;
    private readonly HubToken _token;
    private readonly JsonSerializerOptions _json;

    public HubAdminClient(HttpClient http, Uri baseUrl, HubToken token, IpcSerializer serializer)
    {
        _http = http;
        _baseUrl = baseUrl;
        _token = token;
        _json = serializer.Options;
    }

    public Task<HubAdminOverview> OverviewAsync(int hours, CancellationToken cancellationToken) =>
        GetAsync<HubAdminOverview>($"overview?hours={Math.Clamp(hours, 1, 168)}", "read the overview", cancellationToken);

    public async Task<IReadOnlyList<HubAdminMessage>> MessagesAsync(HubMessageQuery query, CancellationToken cancellationToken)
    {
        var parts = new List<string> { $"limit={Math.Clamp(query.Limit, 1, 200)}" };
        Add(parts, "from", query.From);
        Add(parts, "to", query.To);
        Add(parts, "q", query.Text);
        Add(parts, "before", query.Before);
        Add(parts, "since", query.Since?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        if (query.UnreadOnly)
        {
            parts.Add("unread=true");
        }

        return await GetAsync<List<HubAdminMessage>>("messages?" + string.Join('&', parts), "list messages", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a message as the owner.</summary>
    public async Task<HubAdminMessage> SendAsync(string to, string text, string? replyTo, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, "messages", JsonContent.Create(new { to, text, replyTo }, options: _json), "send the message", cancellationToken).ConfigureAwait(false);
        return await ReadAsync<HubAdminMessage>(response, "send the message", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Marks a message read or unread; one that already is (409) counts as done.</summary>
    public async Task MarkAsync(string messageId, bool read, CancellationToken cancellationToken)
    {
        try
        {
            await PostAsync($"messages/{Uri.EscapeDataString(messageId)}/{(read ? "read" : "unread")}", null, read ? "mark the message read" : "mark the message unread", cancellationToken).ConfigureAwait(false);
        }
        catch (HubException ex) when (ex.Status == HttpStatusCode.Conflict)
        {
            // Tolerable: someone else got there first, and the message is already in the state asked for.
            System.Diagnostics.Trace.TraceInformation($"Hub admin: message {messageId} was already {(read ? "read" : "unread")}: {ex.Message}");
        }
    }

    /// <summary>Resets the sender's limit counters and any hold on it. Keys hold slashes and spaces, so they go in the body.</summary>
    public Task ReleaseAsync(string key, CancellationToken cancellationToken) =>
        PostAsync("agents/release", JsonContent.Create(new { key }, options: _json), "reset the limits", cancellationToken);

    public async Task RemoveAliasAsync(string agentKey, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Delete, $"agents/alias?key={Uri.EscapeDataString(agentKey)}", null, "remove the alias", cancellationToken).ConfigureAwait(false);
    }

    private static void Add(List<string> parts, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            parts.Add($"{name}={Uri.EscapeDataString(value.Trim())}");
        }
    }

    private async Task PostAsync(string path, HttpContent? content, string what, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, path, content, what, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> GetAsync<T>(string path, string what, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, what, cancellationToken).ConfigureAwait(false);
        return await ReadAsync<T>(response, what, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, string what, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(_json, cancellationToken).ConfigureAwait(false)
                ?? throw new HubException($"The hub returned nothing when asked to {what}.", response.StatusCode);
        }
        catch (JsonException ex)
        {
            throw new HubException($"The hub's answer to '{what}' isn't valid JSON.", response.StatusCode, ex);
        }
    }

    /// <summary>Sends one request; a non-success status becomes a <see cref="HubException"/> that says what to do about it.</summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, string what, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, new Uri(_baseUrl, Root + path)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token.Read());
        request.Headers.Add("X-Attention-Machine", Environment.MachineName);
        request.Headers.Add(AppVersion.Header, AppVersion.Current.Wire);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new HubException($"The hub at {_baseUrl} is unreachable.", inner: ex);
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        var status = response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        response.Dispose();
        throw new HubException(status switch
        {
            HttpStatusCode.NotFound => $"The hub at {_baseUrl} has no admin API yet (404 on {Root}{path}).",
            HttpStatusCode.Unauthorized => "The hub doesn't know this PC's admin token; register its label and hash on the hub.",
            HttpStatusCode.Forbidden => "This PC's token isn't an admin token on the hub (403).",
            _ => $"The hub couldn't {what} ({(int)status}): {(body.Length > 300 ? body[..300] : body)}",
        }, status);
    }
}

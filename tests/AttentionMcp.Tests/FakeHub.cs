using System.Net;

namespace AttentionMcp.Tests;

public sealed record SentRequest(string Method, string Url, string? Authorization, string? Machine, string? LastEventId, string? Accept, string? Body, string? AgentLink = null, string? AgentId = null, string? Version = null, bool Listening = false, bool Observer = false);

/// <summary>An in-process stand-in for the hub: records each request and answers with <see cref="Reply"/>.</summary>
public sealed class FakeHub : HttpMessageHandler
{
    public List<SentRequest> Requests { get; } = [];

    public Func<SentRequest, HttpResponseMessage> Reply { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var sent = new SentRequest(
            request.Method.Method,
            request.RequestUri!.ToString(),
            request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues("X-Attention-Machine", out var m) ? m.Single() : null,
            request.Headers.TryGetValues("Last-Event-ID", out var l) ? l.Single() : null,
            request.Headers.Accept.FirstOrDefault()?.MediaType,
            request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken),
            request.Headers.TryGetValues("X-Attention-Agent-Link", out var a) ? a.Single() : null,
            request.Headers.TryGetValues("X-Attention-Agent-Id", out var i) ? i.Single() : null,
            request.Headers.TryGetValues("X-Attention-Client-Version", out var v) ? v.Single() : null,
            request.Headers.Contains("X-Attention-Listening"),
            request.Headers.Contains("X-Attention-Observer"));
        lock (Requests)
        {
            Requests.Add(sent);
        }

        return Reply(sent);
    }
}

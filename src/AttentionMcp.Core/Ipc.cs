using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AttentionMcp.Core;

public enum IpcOperation
{
    Ping,
    Submit,
    Wait,
    Cancel,
    List,
    Shutdown,

    /// <summary>wait-mail: block until the host's hub stream sees mail that may be for <see cref="IpcCommand.AgentKey"/>.</summary>
    WaitMail,
}

public sealed record IpcCommand
{
    public IpcOperation Op { get; init; }

    public AttentionRequest? Request { get; init; }

    public string? RequestId { get; init; }

    public int WaitSeconds { get; init; }

    /// <summary>For Wait: if the client disconnects before the request resolves, cancel the request.</summary>
    public bool CancelOnDisconnect { get; init; }

    public string? Reason { get; init; }

    public bool PendingOnly { get; init; }

    /// <summary>For WaitMail: the waiting agent's hub key, e.g. x/local_….</summary>
    public string? AgentKey { get; init; }

    /// <summary>For WaitMail: mail seen by the host at or after this time also counts (the caller was reading its inbox).</summary>
    public DateTimeOffset? Since { get; init; }
}

public sealed record IpcReply
{
    public bool Ok { get; init; }

    public string? Error { get; init; }

    /// <summary>Machine-readable error code, e.g. "rate_limited".</summary>
    public string? Code { get; init; }

    public AttentionResponse? Response { get; init; }

    public IReadOnlyList<AttentionRecord>? Records { get; init; }

    /// <summary>For WaitMail: true when mail may have arrived, false on timeout.</summary>
    public bool? MailArrived { get; init; }
}

public sealed record AttentionEndpoint(string PipeName)
{
    public static AttentionEndpoint ForCurrentUser() => new($"AttentionMcp-{Environment.UserName}");
}

public sealed class IpcSerializer
{
    public JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public Encoding Encoding { get; } = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public T Deserialize<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, Options) ?? throw new InvalidDataException("Empty JSON payload.");
}

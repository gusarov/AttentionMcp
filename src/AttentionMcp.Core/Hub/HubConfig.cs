using System.Text.Json;
using System.Text.Json.Nodes;

namespace AttentionMcp.Core.Hub;

/// <summary>
/// Hub mode is opt-in: it is on only when a hub URL is configured (by <c>install-claude-code --hub --hub-url URL</c>, or
/// ATTENTION_HUB_URL) and the matching token file exists. Without both, everything stays local.
/// </summary>
/// <param name="PatDirectory">Where token files live; ~/.pat when null.</param>
public sealed record HubConfig(Uri Url, string? PatDirectory = null)
{
    public const string UrlVariable = "ATTENTION_HUB_URL";

    /// <summary>%LOCALAPPDATA%\AttentionMcp\hub.json, shared by the host, the CLI and the headers helper.</summary>
    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AttentionMcp", "hub.json");

    /// <summary>
    /// The agent token (CLI, Claude Code's headers helper): ~/.pat/&lt;hub host&gt;@attention, following the ~/.pat convention
    /// of naming a secret's file after its URL and scope.
    /// </summary>
    public HubToken AgentToken => Token("attention");

    /// <summary>The desktop notifier's own token: ~/.pat/&lt;hub host&gt;@attention-notifier.</summary>
    public HubToken NotifierToken => Token("attention-notifier");

    /// <summary>The hub owner's admin token, on the owner's PC only: ~/.pat/&lt;hub host&gt;@attention-admin.</summary>
    public HubToken AdminToken => Token("attention-admin");

    /// <summary>The configured hub, or null when hub mode isn't set up. ATTENTION_HUB_URL overrides the file.</summary>
    /// <exception cref="InvalidOperationException">The file exists but isn't a valid hub config.</exception>
    public static HubConfig? Load() => Load(Environment.GetEnvironmentVariable(UrlVariable), FilePath);

    public static HubConfig? Load(string? overrideUrl, string path)
    {
        if (Parse(overrideUrl) is { } fromVariable)
        {
            return new HubConfig(fromVariable);
        }

        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var url = JsonNode.Parse(File.ReadAllText(path))?["url"]?.GetValue<string>();
            return Parse(url) is { } fromFile ? new HubConfig(fromFile) : throw new InvalidOperationException($"{path} has no valid \"url\".");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Cannot read the hub config {path}.", ex);
        }
    }

    /// <summary>An absolute http(s) URL with a trailing slash, so relative API paths resolve under it; null otherwise.</summary>
    public static Uri? Parse(string? url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        return uri.AbsolutePath.EndsWith('/') ? uri : new Uri(uri + "/");
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, new JsonObject { ["url"] = Url.ToString() }.ToJsonString() + Environment.NewLine);
    }

    private HubToken Token(string scope) => new(Path.Combine(
        PatDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pat"),
        $"{Url.Authority}@{scope}"));
}

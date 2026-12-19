using System.Text.Json.Nodes;

namespace AttentionMcp.Core.Hub;

/// <summary>The headers an agent sends to the hub's MCP endpoint (printed by <c>hub-headers</c> for Claude Code's headersHelper).</summary>
public static class HubIdentity
{
    public static JsonObject Headers(string token, string machine, AgentIdentity agent)
    {
        var headers = new JsonObject
        {
            ["Authorization"] = $"Bearer {token}",
            ["X-Attention-Machine"] = machine,
            [AppVersion.Header] = AppVersion.Current.Wire,
        };

        foreach (var (name, value) in agent.Headers())
        {
            headers[name] = value;
        }

        return headers;
    }
}

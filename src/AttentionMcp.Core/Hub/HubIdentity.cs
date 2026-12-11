using System.Text.Json.Nodes;

namespace AttentionMcp.Core.Hub;

/// <summary>The headers an agent sends to the hub's MCP endpoint (printed by <c>hub-headers</c> for Claude Code's headersHelper).</summary>
public static class HubIdentity
{
    public static JsonObject Headers(string token, string machine, string? agentLink)
    {
        var headers = new JsonObject
        {
            ["Authorization"] = $"Bearer {token}",
            ["X-Attention-Machine"] = machine,
        };

        // Only a link the notifiers would open; anything else would just be dropped by the hub.
        if (SessionLinks.IsAllowed(agentLink))
        {
            headers["X-Attention-Agent-Link"] = agentLink;
        }

        return headers;
    }
}

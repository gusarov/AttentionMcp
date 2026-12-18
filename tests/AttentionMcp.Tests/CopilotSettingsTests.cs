using System.Text.Json.Nodes;
using AttentionMcp.Core;
using AttentionMcp.Core.Hub;

namespace AttentionMcp.Tests;

public sealed class CopilotSettingsTests
{
    private const string Exe = @"C:\Tools\Attention\AttentionMcp.Server.exe";
    private readonly CopilotSettings _settings = new();

    [Theory]
    [InlineData("gusarov", "gusarov")]
    [InlineData("Dmitry-Gusarov", "dmitry-gusarov")]
    [InlineData("dgusarov_contoso", "dgusarov-contoso")]
    [InlineData(" GUSAROV.INC ", "gusarov-inc")]
    public void Account_IsWhatTheHubAcceptsInAKey(string login, string account) =>
        Assert.Equal(account, CopilotSettings.Account(login));

    [Fact]
    public void Account_WithNothingUsable_IsRefused() =>
        Assert.Throws<ArgumentException>(() => CopilotSettings.Account("__"));

    [Fact]
    public void EachAppAndAccount_IsItsOwnAgent_AndAValidHubId()
    {
        var ids = new[] { CopilotApp.Cli, CopilotApp.VsCode, CopilotApp.VisualStudio }
            .SelectMany(app => new[] { "gusarov", "dgusarov_contoso" }.Select(account => CopilotSettings.AgentId(app, account)))
            .ToList();

        Assert.Equal(6, ids.Distinct().Count());
        Assert.Contains("copilot-vscode/gusarov", ids);
        Assert.All(ids, id => Assert.Equal(id, AgentIdentity.Create(null, id).Id));
    }

    [Fact]
    public void Install_AddsTheBridge_AndKeepsOtherServers()
    {
        var config = JsonNode.Parse("""
            // VS Code allows comments
            { "servers": { "github": { "type": "http", "url": "https://api.githubcopilot.com/mcp/" }, }, "inputs": [] }
            """, documentOptions: CopilotSettings.JsonOptions)!.AsObject();

        Assert.True(_settings.Install(config, CopilotApp.VsCode, Exe, "copilot-vscode/gusarov"));

        Assert.Equal("https://api.githubcopilot.com/mcp/", config["servers"]!["github"]!["url"]!.GetValue<string>());
        var ours = config["servers"]!["attention"]!;
        Assert.Equal("stdio", ours["type"]!.GetValue<string>());
        Assert.Equal(Exe, ours["command"]!.GetValue<string>());
        Assert.Equal(["hub-bridge", "--agent", "copilot-vscode/gusarov"], ours["args"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Equal("copilot-vscode/gusarov", _settings.InstalledAgent(config, CopilotApp.VsCode));
        Assert.False(_settings.Install(config, CopilotApp.VsCode, Exe, "copilot-vscode/gusarov"));
    }

    [Fact]
    public void CopilotCli_UsesMcpServers_WithAllTools()
    {
        var config = new JsonObject();

        _settings.Install(config, CopilotApp.Cli, Exe, "copilot-cli/gusarov");

        Assert.Equal("*", config["mcpServers"]!["attention"]!["tools"]![0]!.GetValue<string>());
        Assert.Null(config["servers"]);
        Assert.True(_settings.Uninstall(config, CopilotApp.Cli));
        Assert.Null(_settings.InstalledAgent(config, CopilotApp.Cli));
    }

    [Fact]
    public void CopilotCliLogin_ReadsTheLastSignedInUser_FromAConfigWithComments() =>
        Assert.Equal("gusarov", CopilotSettings.CopilotCliLogin("""
            // User settings belong in settings.json.
            { "lastLoggedInUser": { "host": "https://github.com", "login": "gusarov" }, "loggedInUsers": [] }
            """));
}

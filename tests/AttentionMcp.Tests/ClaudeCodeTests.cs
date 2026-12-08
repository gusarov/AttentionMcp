using System.Text.Json;
using System.Text.Json.Nodes;
using AttentionMcp.Core;

namespace AttentionMcp.Tests;

public sealed class ClaudeCodeHookTests
{
    private readonly ClaudeCodeHook _hook = new();

    [Fact]
    public void PermissionRequest_BecomesAHarnessAsk_WithTheCommand()
    {
        var request = _hook.CreateRequest(Input("""
            {"hook_event_name":"PermissionRequest","session_id":"abcdef123456","cwd":"C:\\src\\Repo",
             "tool_name":"Bash","tool_input":{"command":"npm test","description":"Run tests"}}
            """))!;

        Assert.Equal(AttentionKind.Ask, request.Kind);
        Assert.True(request.FromHarness);
        Assert.Equal("Allow Bash?", request.Title);
        Assert.Contains("npm test", request.Message);
        Assert.Contains("Run tests", request.Message);
        Assert.Equal([ClaudeCodeHook.AllowOption, ClaudeCodeHook.DenyOption], request.Options);
        Assert.Equal("Claude Code · Repo", request.Source);
        Assert.Equal("claude-code hooks · Repo · abcdef12", request.Session);
        Assert.Equal(ClaudeCodeHook.PermissionPopupSeconds, request.TimeoutSeconds);
    }

    [Fact]
    public void PermissionRequest_WithSuggestions_OffersAlwaysAllow_AndReturnsTheSuggestedRules()
    {
        var input = Input("""
            {"hook_event_name":"PermissionRequest","cwd":"C:\\src\\Repo","tool_name":"mcp__github__create_issue",
             "tool_input":{"title":"x"},
             "permission_suggestions":[{"type":"addRules","rules":[{"toolName":"mcp__github__create_issue"}],"behavior":"allow","destination":"localSettings"}]}
            """);
        var request = _hook.CreateRequest(input)!;
        Assert.Equal("Allow github · create_issue?", request.Title);
        Assert.Contains(ClaudeCodeHook.AlwaysAllowOption, request.Options);

        var output = Output(input, Answered(ClaudeCodeHook.AlwaysAllowOption));

        Assert.Equal("PermissionRequest", output["hookSpecificOutput"]!["hookEventName"]!.GetValue<string>());
        Assert.Equal("allow", output["hookSpecificOutput"]!["decision"]!["behavior"]!.GetValue<string>());
        Assert.Equal("addRules", output["hookSpecificOutput"]!["decision"]!["updatedPermissions"]![0]!["type"]!.GetValue<string>());
    }

    [Fact]
    public void Deny_CarriesTheTypedNote()
    {
        var input = Input("""{"hook_event_name":"PermissionRequest","tool_name":"Bash","tool_input":{"command":"rm -rf x"}}""");

        var decision = Output(input, Answered(ClaudeCodeHook.DenyOption, "use git clean"))["hookSpecificOutput"]!["decision"]!;

        Assert.Equal("deny", decision["behavior"]!.GetValue<string>());
        Assert.Contains("use git clean", decision["message"]!.GetValue<string>());
        Assert.Null(decision["updatedPermissions"]);
    }

    [Fact]
    public void TextWithoutAButton_Denies()
    {
        var input = Input("""{"hook_event_name":"PermissionRequest","tool_name":"Bash","tool_input":{"command":"x"}}""");

        Assert.Equal("deny", Output(input, Answered(null, "not now"))["hookSpecificOutput"]!["decision"]!["behavior"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(AttentionStatus.Dismissed)]
    [InlineData(AttentionStatus.TimedOut)]
    [InlineData(AttentionStatus.Cancelled)]
    public void UnansweredPopup_LeavesTheDecisionToClaudeCode(AttentionStatus status)
    {
        var input = Input("""{"hook_event_name":"PermissionRequest","tool_name":"Bash","tool_input":{"command":"x"}}""");

        Assert.Null(_hook.CreateOutput(input, new AttentionResponse { Status = status }));
    }

    [Fact]
    public void Notification_IsANotify_TitledByType()
    {
        var request = _hook.CreateRequest(Input("""
            {"hook_event_name":"Notification","notification_type":"idle_prompt","message":"Claude is waiting for your input"}
            """))!;

        Assert.Equal(AttentionKind.Notify, request.Kind);
        Assert.Equal("Claude is waiting for your input", request.Title);
        Assert.True(request.FromHarness);
    }

    [Fact]
    public void Stop_SummarisesTheLastMessage_AndSkipsStopHookContinuations()
    {
        var request = _hook.CreateRequest(Input("""{"hook_event_name":"Stop","last_assistant_message":"All tests pass."}"""))!;
        Assert.Equal("Claude finished", request.Title);
        Assert.Equal("All tests pass.", request.Message);
        Assert.Equal(AttentionLevel.Success, request.Level);

        Assert.Null(_hook.CreateRequest(Input("""{"hook_event_name":"Stop","stop_hook_active":true}""")));
    }

    [Fact]
    public void Stop_ReplacesTheSessionsEarlierStop_OnlyWithinTheSession()
    {
        var first = _hook.CreateRequest(Input("""{"hook_event_name":"Stop","session_id":"s1"}"""))!;
        var again = _hook.CreateRequest(Input("""{"hook_event_name":"Stop","session_id":"s1"}"""))!;
        var other = _hook.CreateRequest(Input("""{"hook_event_name":"Stop","session_id":"s2"}"""))!;
        var notification = _hook.CreateRequest(Input("""{"hook_event_name":"Notification","session_id":"s1","message":"hi"}"""))!;

        Assert.NotNull(first.ReplaceKey);
        Assert.Equal(first.ReplaceKey, again.ReplaceKey);
        Assert.NotEqual(first.ReplaceKey, other.ReplaceKey);
        Assert.Null(notification.ReplaceKey);

        Assert.True(first.Automatic);
        Assert.False(notification.Automatic);
        Assert.True(_hook.CreateRequest(Input("""{"hook_event_name":"Notification","notification_type":"idle_prompt"}"""))!.Automatic);
        Assert.False(_hook.CreateRequest(Input("""{"hook_event_name":"Notification","notification_type":"elicitation_dialog"}"""))!.Automatic);
    }

    [Fact]
    public void OtherEvents_AreIgnored()
    {
        Assert.Null(_hook.CreateRequest(Input("""{"hook_event_name":"PreToolUse","tool_name":"Bash"}""")));
    }

    private static JsonElement Input(string json) => JsonDocument.Parse(json).RootElement;

    private static AttentionResponse Answered(string? choice, string? text = null) =>
        new() { Status = AttentionStatus.Answered, Choice = choice, Text = text };

    private JsonNode Output(JsonElement input, AttentionResponse response) =>
        JsonNode.Parse(_hook.CreateOutput(input, response) ?? throw new InvalidOperationException("No output."))!;
}

public sealed class ClaudeCodeSettingsTests
{
    private const string Exe = @"C:\Tools\Attention\AttentionMcp.Server.exe";

    private readonly ClaudeCodeSettings _settings = new();

    [Fact]
    public void Install_AddsExecFormHooks_AndKeepsForeignHooks()
    {
        var settings = Parse("""
            {"model":"opus","hooks":{"Stop":[{"hooks":[{"type":"command","command":"python other.py"}]}]}}
            """);

        Assert.True(_settings.Install(settings, Exe, permissionPopups: true));

        Assert.Equal("opus", settings["model"]!.GetValue<string>());
        var stop = settings["hooks"]!["Stop"]!.AsArray();
        Assert.Equal(2, stop.Count);
        Assert.Equal("python other.py", stop[0]!["hooks"]![0]!["command"]!.GetValue<string>());
        var ours = stop[1]!["hooks"]![0]!;
        Assert.Equal(Exe, ours["command"]!.GetValue<string>());
        Assert.Equal(ClaudeCodeSettings.HookVerb, ours["args"]![0]!.GetValue<string>());
        Assert.Equal(ClaudeCodeSettings.PermissionHookTimeoutSeconds, settings["hooks"]!["PermissionRequest"]![0]!["hooks"]![0]!["timeout"]!.GetValue<int>());
        Assert.DoesNotContain("permission_prompt", settings["hooks"]!["Notification"]![0]!["matcher"]!.GetValue<string>());
        Assert.True(_settings.IsInstalled(settings));
    }

    [Fact]
    public void Install_IsIdempotent()
    {
        var settings = new JsonObject();
        _settings.Install(settings, Exe, permissionPopups: true);
        var first = settings.ToJsonString();

        Assert.False(_settings.Install(settings, Exe, permissionPopups: true));
        Assert.Equal(first, settings.ToJsonString());
    }

    [Fact]
    public void Install_WithoutPermissionPopups_NotifiesAboutPermissionPrompts()
    {
        var settings = new JsonObject();
        _settings.Install(settings, Exe, permissionPopups: false);

        Assert.Null(settings["hooks"]!["PermissionRequest"]);
        Assert.Contains("permission_prompt", settings["hooks"]!["Notification"]![0]!["matcher"]!.GetValue<string>());
    }

    [Fact]
    public void Install_WithoutStopNotifications_DropsAnEarlierStopHook()
    {
        var settings = new JsonObject();
        _settings.Install(settings, Exe, permissionPopups: true);

        Assert.True(_settings.Install(settings, Exe, permissionPopups: true, stopNotifications: false));

        Assert.Null(settings["hooks"]!["Stop"]);
        Assert.NotNull(settings["hooks"]!["Notification"]);
        Assert.NotNull(settings["hooks"]!["PermissionRequest"]);
    }

    [Fact]
    public void Uninstall_RemovesOnlyOurHooks_AndEmptyContainers()
    {
        var settings = Parse("""
            {"hooks":{"Stop":[{"hooks":[{"type":"command","command":"python other.py"}]}]}}
            """);
        _settings.Install(settings, Exe, permissionPopups: true);

        Assert.True(_settings.Uninstall(settings));

        Assert.Equal("""{"hooks":{"Stop":[{"hooks":[{"type":"command","command":"python other.py"}]}]}}""", settings.ToJsonString());
        Assert.False(_settings.Uninstall(settings));

        var onlyOurs = new JsonObject();
        _settings.Install(onlyOurs, Exe, permissionPopups: true);
        _settings.Uninstall(onlyOurs);
        Assert.Equal("{}", onlyOurs.ToJsonString());
    }

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();
}

public sealed class ClaudeCodeInstructionsTests
{
    private readonly ClaudeCodeInstructions _instructions = new();

    [Fact]
    public void Upsert_AppendsTheBlock_AfterExistingRules()
    {
        var text = _instructions.Upsert("# Global rules\n\n- be nice\n", "# Desktop attention\n- notify");

        Assert.StartsWith("# Global rules\n\n- be nice\n\n" + ClaudeCodeInstructions.BeginMarker, text);
        Assert.EndsWith(ClaudeCodeInstructions.EndMarker + "\n", text);
        Assert.Contains("- notify", text);
    }

    [Fact]
    public void Upsert_ReplacesTheBlockInPlace_AndIsIdempotent()
    {
        var first = _instructions.Upsert("intro\n", "old guidance") + "\nmy later rule\n";

        var second = _instructions.Upsert(first, "new guidance");

        Assert.DoesNotContain("old guidance", second);
        Assert.Contains("new guidance", second);
        Assert.EndsWith("my later rule\n", second);
        Assert.Equal(second, _instructions.Upsert(second, "new guidance"));
    }

    [Fact]
    public void Remove_RestoresTheSurroundingText()
    {
        var original = "# Global rules\n\n- be nice\n";

        Assert.Equal(original, _instructions.Remove(_instructions.Upsert(original, "guidance")));
        Assert.Equal("", _instructions.Remove(_instructions.Upsert("", "guidance")));
        Assert.Null(_instructions.Remove(original));
    }
}

public sealed class SkillBodyTests
{
    [Fact]
    public void BodyOf_DropsTheFrontMatter()
    {
        var body = new ClaudeCodeInstructions().BodyOf("---\r\nname: attention\r\ndescription: x\r\n---\r\n\r\n# Desktop attention\r\n- notify\r\n");

        Assert.Equal("# Desktop attention\n- notify", body);
    }

    [Fact]
    public void BodyOf_KeepsTextWithoutFrontMatter() =>
        Assert.Equal("# Rules", new ClaudeCodeInstructions().BodyOf("# Rules\n"));

    [Fact]
    public void TheRepositorySkill_HasFrontMatterAndABody()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "skills", "attention", "SKILL.md");
        var skill = File.ReadAllText(path);

        var body = new ClaudeCodeInstructions().BodyOf(skill);

        Assert.StartsWith("---", skill);
        Assert.StartsWith("# Desktop attention", body);
        Assert.DoesNotContain("description:", body);
    }
}

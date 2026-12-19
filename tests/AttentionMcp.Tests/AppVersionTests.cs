using System.Text.RegularExpressions;
using AttentionMcp.Core;
using AttentionMcp.Core.Hub;

namespace AttentionMcp.Tests;

public sealed class AppVersionTests
{
    [Fact]
    public void Parse_SplitsTheNumberFromTheCommit_AndShortensTheCommit()
    {
        var built = AppVersion.Parse("1.0.46+5c624721f183c4fe20d87854cf3309db6560f20a");
        var plain = AppVersion.Parse("1.0.46");
        var missing = AppVersion.Parse(null);

        Assert.Equal(new AppVersion("1.0.46", "5c62472"), built);
        Assert.Equal("1.0.46 (5c62472)", built.Display);
        Assert.Equal("1.0.46+5c62472", built.Wire);
        Assert.Equal("1.0.46", plain.Display);
        Assert.Equal("1.0.46", plain.Wire);
        Assert.Equal("0.0.0", missing.Number);
    }

    [Fact]
    public void Current_ComesFromTheBuild_AsOneNumberPerCommit()
    {
        Assert.Matches(new Regex(@"^1\.0\.\d+\z"), AppVersion.Current.Number);
        Assert.NotEqual("1.0.0", AppVersion.Current.Number);
        Assert.Matches(new Regex(@"^[0-9a-f]{7}\z"), AppVersion.Current.Commit!);
    }

    [Fact]
    public void TheMcpHeaders_CarryTheVersion()
    {
        var headers = HubIdentity.Headers("t", "WORK-PC", AgentIdentity.None);

        Assert.Equal(AppVersion.Current.Wire, headers[AppVersion.Header]!.GetValue<string>());
    }
}

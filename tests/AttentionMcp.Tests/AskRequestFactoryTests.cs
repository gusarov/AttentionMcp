using AttentionMcp.Core;

namespace AttentionMcp.Tests;

public sealed class AskRequestFactoryTests
{
    private readonly AskRequestFactory _factory = new();

    [Fact]
    public void AutoSelect_DefaultsToFirstRecommended_WithCanonicalCasing()
    {
        var request = _factory.Create(Spec() with { Recommended = ["run tests"], AutoSelectRecommended = true, TimeoutSeconds = 60 });

        Assert.Equal(["Run tests"], request.Recommended);
        Assert.Equal("Run tests", request.DefaultOption);
    }

    [Fact]
    public void ExplicitDefault_WinsOverAutoSelect()
    {
        var request = _factory.Create(Spec() with
        {
            Recommended = ["Run tests"],
            AutoSelectRecommended = true,
            DefaultOption = "Push now",
            TimeoutSeconds = 60,
        });

        Assert.Equal("Push now", request.DefaultOption);
    }

    [Theory]
    [InlineData("Deploy", null, false, 60)]
    [InlineData(null, "Deploy", false, 60)]
    [InlineData(null, null, true, 60)]
    [InlineData("Run tests", null, true, 0)]
    public void InconsistentSpecs_AreRejected(string? recommended, string? reasonKey, bool autoSelect, int timeout)
    {
        var spec = Spec() with
        {
            Recommended = recommended is null ? [] : [recommended],
            OptionReasons = reasonKey is null ? null : new Dictionary<string, string> { [reasonKey] = "why" },
            AutoSelectRecommended = autoSelect,
            TimeoutSeconds = timeout,
        };

        Assert.Throws<ArgumentException>(() => _factory.Create(spec));
    }

    [Fact]
    public void Reasons_AreKeyedByCanonicalOption()
    {
        var request = _factory.Create(Spec() with { OptionReasons = new Dictionary<string, string> { ["PUSH NOW"] = " faster " } });

        Assert.Equal("faster", request.OptionReasons["Push now"]);
    }

    private static AskSpec Spec() => new() { Title = "Run tests?", Options = ["Run tests", "Push now"] };
}

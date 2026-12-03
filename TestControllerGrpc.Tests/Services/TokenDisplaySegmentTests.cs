using TestControllerGrpc.Services;

namespace TestControllerGrpc.Tests.Services;

public class TokenDisplaySegmentTests
{
    private static (string, TokenLayer)? Lookup(string name) => name switch
    {
        "_Host" => ("jvgr1", TokenLayer.Profile),
        "_AdminPassword" => ("hunter2", TokenLayer.Global),
        _ => null,
    };

    [Fact]
    public void Segment_Should_SplitLiteralsAndTokens_When_TheTextMixesThem()
    {
        var segments = TokenDisplay.Segment(@"\\[_Host]\c$ x", Lookup);

        Assert.Equal([@"\\", "jvgr1", @"\c$ x"], segments.Select(s => s.Text));
        Assert.Equal("[_Host] = jvgr1 - from Profile", segments[1].Tooltip);
    }

    [Fact]
    public void Segment_Should_MaskTheValue_When_TheTokenIsASecret()
    {
        var segment = Assert.Single(TokenDisplay.Segment("[_AdminPassword]", Lookup));

        Assert.Equal(TokenDisplay.Mask, segment.Text);
        Assert.DoesNotContain("hunter2", segment.Tooltip);
        Assert.EndsWith("(secret, masked)", segment.Tooltip);
    }

    [Fact]
    public void Segment_Should_SayNotSet_When_TheTokenHasNoValue()
    {
        var segment = Assert.Single(TokenDisplay.Segment("[_Missing]", Lookup));

        Assert.True(segment.IsUnresolved);
        Assert.Equal("[_Missing] not set", segment.Text);
    }
}

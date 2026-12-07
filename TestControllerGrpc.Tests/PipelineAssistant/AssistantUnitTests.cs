using System.Xml.Linq;
using TestController.Persistence.PipelineAssistant;
using TestControllerGrpc.Core.PipelineAssistant;

namespace TestControllerGrpc.Tests.PipelineAssistant;

public sealed class SimilarityTests
{
    // Values from the Python difflib documentation.
    [Theory]
    [InlineData("tide", "diet", 0.25)]
    [InlineData("diet", "tide", 0.5)]
    [InlineData("abcd", "bcde", 0.75)]
    [InlineData("same", "same", 1.0)]
    [InlineData("", "", 1.0)]
    [InlineData("abc", "xyz", 0.0)]
    public void Ratio_Should_MatchDifflib_When_GivenDocumentedPairs(string a, string b, double expected) =>
        Assert.Equal(expected, Similarity.Ratio(a, b), 6);

    [Fact]
    public void CloseMatch_Should_ReturnBestCandidate_When_SeveralPassTheCutoff() =>
        Assert.Equal("apple", Similarity.CloseMatch("appel", ["ape", "apple", "peach", "puppy"], 0.6));

    [Fact]
    public void CloseMatch_Should_ReturnNull_When_NothingReachesTheCutoff() =>
        Assert.Null(Similarity.CloseMatch("zzz", ["ape", "apple"], 0.6));

    [Theory]
    [InlineData("abx", "aby")]
    [InlineData("aby", "abx")]
    public void CloseMatch_Should_PreferTheLargerName_When_ScoresTie(string first, string second) =>
        Assert.Equal("aby", Similarity.CloseMatch("ab", [first, second], 0.6));
}

public sealed class FirstDiffTests
{
    [Fact]
    public void FirstDiff_Should_ReturnNull_When_TreesMatch() =>
        Assert.Null(GoldenRequestTests.FirstDiff(XElement.Parse("<W a='1'><R t='x'/></W>"), XElement.Parse("<W a='1'><R t='x'/></W>")));

    [Theory]
    [InlineData("<W a='2'><R t='x'/></W>", "W@a")]
    [InlineData("<W a='1'><R t='y'/></W>", "W/R[0]@t")]
    [InlineData("<W a='1'><R t='x'/><R t='x'/></W>", "2 children")]
    [InlineData("<W a='1'><S t='x'/></W>", "element S != R")]
    public void FirstDiff_Should_ReportTheDifference_When_TreesDiffer(string got, string expected)
    {
        var diff = GoldenRequestTests.FirstDiff(XElement.Parse(got), XElement.Parse("<W a='1'><R t='x'/></W>"), "W");
        Assert.NotNull(diff);
        Assert.Contains(expected, diff);
    }
}

public sealed class SqliteLearnStoreTests : IDisposable
{
    private readonly string _db = Path.Combine(Path.GetTempPath(), "learn-" + Guid.NewGuid().ToString("N")[..8] + ".db");

    public void Dispose()
    {
        try { File.Delete(_db); } catch (IOException) { }
    }

    [Fact]
    public void Learned_Should_PromoteSynonym_When_SeenEnoughTimesAcrossInstances()
    {
        new SqliteLearnStore(_db).ObserveSynonym("five box", "pool", "Five Nodes");
        Assert.Empty(new SqliteLearnStore(_db).Learned("pool", 2));

        new SqliteLearnStore(_db).ObserveSynonym("five box", "pool", "Five Nodes");

        Assert.Equal("Five Nodes", new SqliteLearnStore(_db).Learned("pool", 2)["five box"]);
    }

    [Fact]
    public void Learned_Should_NeverPromote_When_AnswersContradict()
    {
        var store = new SqliteLearnStore(_db);
        for (var i = 0; i < 3; i++) store.ObserveSynonym("big", "pool", "Five Nodes");
        store.ObserveSynonym("big", "pool", "Three Nodes");

        Assert.Empty(store.Learned("pool", 2));
    }

    [Fact]
    public void LastAcceptedSlotsJson_Should_IgnoreRejected_When_NewerProposalNotAccepted()
    {
        var store = new SqliteLearnStore(_db);
        store.Record("a", "{\"x\":1}", ["T1"], accepted: true, problems: 0);
        store.Record("b", "{\"x\":2}", ["T2"], accepted: false, problems: 1);

        Assert.Equal("{\"x\":1}", new SqliteLearnStore(_db).LastAcceptedSlotsJson());
    }
}

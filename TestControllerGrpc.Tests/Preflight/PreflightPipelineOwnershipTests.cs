using Moq;
using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Models;

namespace TestControllerGrpc.Tests.Preflight;

/// <summary>Pre-flight must only report structure issues of the pipeline it checks, matched by exact name.</summary>
public sealed class PreflightPipelineOwnershipTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pf-owner-" + Guid.NewGuid().ToString("N")[..8]);

    public PreflightPipelineOwnershipTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private WatchItemConfig Pipeline(string tag, params IActionNode[] steps)
    {
        var file = Path.Combine(_dir, "config.json");
        File.WriteAllText(file, """{ "global": { "_ReleaseName": "SP2026" }, "profiles": { "Sanity": {} } }""");
        var children = new List<IActionNode> { new InitializeConfig { Tag = "Init", ParameterFile = file, Profile = "Sanity" } };
        children.AddRange(steps);
        return new WatchItemConfig
        {
            Tag = tag, Path = $@"C:\Triggers\{tag}", Filter = "*.txt",
            Events = [new EventConfig { Type = "Renamed", Children = children }],
        };
    }

    private static PreflightReport Run(WatchListConfig config, WatchItemConfig pipeline)
    {
        var fs = new Mock<IPreflightFileSystem>();
        fs.Setup(f => f.CheckDirectory(It.IsAny<string>())).Returns(PathAccess.Exists);
        fs.Setup(f => f.CheckFile(It.IsAny<string>())).Returns(PathAccess.Exists);
        fs.SetupGet(f => f.Identity).Returns("test");
        return new PreflightRunner(fs.Object, PreflightAgentFacts.Unknown)
            .Run(new PreflightRequest { Config = config, Pipeline = pipeline });
    }

    [Fact]
    public void Preflight_Should_IgnoreAnotherPipelinesIssue_When_ItsTagStartsWithThisOne()
    {
        var sp2026 = Pipeline("SP2026");
        var sp2026R2 = Pipeline("SP2026R2", new RefConfig { TemplateID = "Gone" });
        var config = new WatchListConfig { WatchItems = [sp2026, sp2026R2] };

        var own = Run(config, sp2026);
        var other = Run(config, sp2026R2);

        Assert.DoesNotContain(own.Checks, c => c.Detail.Contains("Gone"));
        Assert.Contains(other.Checks, c => c.Group == PreflightGroups.Structure && c.Detail.Contains("Gone"));
    }

    [Theory]
    [InlineData("WatchItem[SP2026]", "WatchItem[SP2026]", true)]
    [InlineData("WatchItem[SP2026].Event[Renamed]", "WatchItem[SP2026]", true)]
    [InlineData("WatchItem[SP2026]/Event[Renamed]", "WatchItem[SP2026]", true)]
    [InlineData("WatchItem[SP2026R2].Event[Renamed]", "WatchItem[SP2026]", false)]
    [InlineData("WatchItem[SP2026 Copy]", "WatchItem[SP2026]", false)]
    public void Owns_Should_MatchOnlyTheExactName_When_TagsShareAPrefix(string path, string owner, bool expected)
    {
        Assert.Equal(expected, NodePathOwner.Owns(path, owner));
    }
}

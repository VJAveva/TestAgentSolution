namespace TestControllerGrpc.Core.PipelineAssistant;

public sealed record PipelinePlan(
    string Tag,
    string Release,
    string Pool,
    bool Patch,
    string Tests,
    string TriggerPath,
    string TriggerFilter,
    string ParamFile,
    IReadOnlyList<(string Template, string? RunWhen)> Refs)
{
    public string Xml { get; init; } = "";
    public string Summary { get; init; } = "";
}

/// <summary>Port of assemble() / _watchitem_xml() in assistant-reference/pipeline_assistant.py.</summary>
public static class Assembler
{
    public static IReadOnlyList<PipelinePlan> Assemble(Understanding u, KnowledgeBase kb)
    {
        var pool = kb.Pools.Pools.Single(p => p.Name == u.Pool);
        var tests = kb.Blocks.Tests.Single(x => x.Name == u.Tests);
        var plans = new List<PipelinePlan>();
        foreach (var (release, patch) in u.Variants)
        {
            var rel = kb.Releases.Releases.Single(r => r.Name == release);
            var refs = new List<(string, string?)>();
            foreach (var stage in kb.Blocks.StageOrder)
            {
                if (stage == "tests")
                {
                    // smoke: false on a release keeps its pipelines without the smoke run
                    if (tests.Name != "smoke" || rel.Smoke)
                        refs.AddRange(tests.Templates.Select(x => (x, (string?)null)));
                    continue;
                }
                if (stage == "patch" && !patch) continue;
                var block = kb.Blocks.Blocks.Single(b => b.Stage == stage);
                refs.Add((block.Template.Replace("{pool}", pool.Name, StringComparison.Ordinal), block.RunWhen));
            }

            var p = new PipelinePlan(
                Tag: $"{release}{(patch ? "P01" : "")}-{pool.PipelineSuffix}",
                Release: release,
                Pool: pool.Name,
                Patch: patch,
                Tests: tests.Name,
                TriggerPath: $@"{kb.Releases.TriggerRoot}\{release}\",
                TriggerFilter: $"{pool.TriggerFile}{(patch ? "P01" : "")}.txt",
                ParamFile: $@"{kb.Releases.ParamRoot}\{release}\{release}-pipeline-config.json",
                Refs: refs);
            plans.Add(p with { Xml = WatchItemXml(p, kb), Summary = Summary(p, kb) });
        }
        return plans;
    }

    private static string Attr(string v) =>
        v.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("&amp;#xA;", "&#xA;");

    private static string MailBody(PipelinePlan p, KnowledgeBase kb)
    {
        var pool = kb.Pools.Pools.Single(x => x.Name == p.Pool);
        var prefix = pool.MailPrefix == "release_display"
            ? kb.Releases.Releases.Single(r => r.Name == p.Release).Display
            : "[_ReleaseName]";
        var parts = new List<string> { $"{prefix}: {pool.MailPoolText} reverted, build [_BuildNumber] installed" };
        if (p.Patch) parts.Add("patch [_PatchBuilds] installed");
        if (kb.Blocks.Tests.Single(t => t.Name == p.Tests).MailText is { Length: > 0 } tt) parts.Add(tt);
        return string.Join(", ", parts) + "." + kb.Defaults.Mail.Tail;
    }

    internal static string WatchItemXml(PipelinePlan p, KnowledgeBase kb)
    {
        var d = kb.Defaults.Mail;
        var w = kb.Defaults.WatchItem;
        var release = kb.Releases.Releases.Single(r => r.Name == p.Release);
        var pool = kb.Pools.Pools.Single(x => x.Name == p.Pool);
        var patchAttr = p.Patch ? " PatchEnabled=\"true\"" : "";
        var refs = string.Join("\n", p.Refs.Select(r =>
            $"          <Ref TemplateID=\"{r.Template}\"" + (r.RunWhen is { } rw ? $" RunWhen=\"{rw}\"" : "") + " />"));
        var title = d.Title.Replace("{tag}", p.Tag, StringComparison.Ordinal);
        var mail = kb.Blocks.Tests.Single(t => t.Name == p.Tests).PipelineMail
            ? $"        <Action Type=\"SendMail\" Order=\"z\" Tag=\"Sending Email\" From=\"{d.From}\" To=\"{d.To}\" " +
              $"Title=\"{Attr(title)}\" Body=\"{Attr(MailBody(p, kb))}\" />\n"
            : "";
        return
            $"  <WatchItem Path=\"{p.TriggerPath}\" Filter=\"{p.TriggerFilter}\" Tag=\"{p.Tag}\" " +
            $"BuildNumberField=\"{w.BuildNumberField}\" DropLocationField=\"{w.DropLocationField}\" " +
            $"BuildBasePath=\"{release.BuildShare}\"{patchAttr}>\n" +
            $"    <Event Type=\"{w.Event}\" ExecutionType=\"Sequential\">\n" +
            $"      <Initialize Tag=\"Initialize {p.Tag}\" ParameterFile=\"{p.ParamFile}\" Profile=\"{pool.Profile}\" />\n" +
            $"      <ActionGroup Tag=\"{p.Tag}\" ExecutionType=\"Sequential\" FailAndContinue=\"true\">\n" +
            "        <ActionGroup Tag=\"Run stages (stop on first failure)\" ExecutionType=\"Sequential\">\n" +
            $"{refs}\n" +
            "        </ActionGroup>\n" +
            mail +
            "      </ActionGroup>\n" +
            "    </Event>\n" +
            "  </WatchItem>";
    }

    private static string Summary(PipelinePlan p, KnowledgeBase kb)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Revert"] = "Revert", ["Prep"] = "Prepare", ["Install"] = "Install", ["InstallPatch"] = "Patch (each patch)",
            ["SmokeSanity"] = "Smoke Set1-Set3", ["WarmTestPrep"] = "WARM test prep", ["RDIUseCase"] = "RDI tests",
            ["WarmUseCase"] = "WARM tests",
        };
        var steps = p.Refs.Select(r =>
        {
            var key = new[] { "InstallPatch", "Install", "Revert", "Prep" }.FirstOrDefault(k => r.Template.StartsWith(k, StringComparison.Ordinal)
                && r.Template.Length > k.Length && kb.Pools.Pools.Any(pool => r.Template == k + pool.Name)) ?? r.Template;
            return names.TryGetValue(key, out var n) ? n : r.Template;
        });
        var agents = string.Join(", ", kb.Pools.Pools.Single(x => x.Name == p.Pool).Agents.Select(a => a.Key));
        return $"{p.Tag}: {string.Join(" -> ", steps)} on {p.Pool} ({agents}); mail [_EmailCheck]. " +
               $"Trigger: drop {p.TriggerFilter} in {p.TriggerPath}";
    }
}

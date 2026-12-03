
using System.Globalization;
using System.IO;
using System.Xml.Linq;
using TestControllerGrpc.Models;

namespace TestControllerGrpc.Services;

/// <summary>
/// Parses and serializes the WatchList XML vocabulary file.
/// Handles all elements: WatchItem, Event, ActionGroup, Action,
/// Initialize, Ref, Template — with full attribute mapping.
/// </summary>
public static class WatchListXmlParser
{
    // ── Read ───────────────────────────────────────────────────────────

    public static WatchListConfig Load(string filePath)
    {
        var doc = XDocument.Load(filePath);
        var root = doc.Root ?? throw new InvalidOperationException("Empty XML");

        var config = new WatchListConfig { FilePath = filePath, XmlSourceDocument = new XDocument(doc) };

        // Parse GlobalVariablesFile attribute from root element
        var globalVarsAttr = root.Attribute("GlobalVariablesFile");
        if (globalVarsAttr is not null)
            config.GlobalVariablesFile = globalVarsAttr.Value;

        // Phase 3.22: detect deprecated install-log attributes once and emit a
        // single warning so users know the attributes will be silently dropped
        // on the next save.
        DetectDeprecatedAttributes(root, config);

        // Parse <Templates> section first (needed for Ref resolution)
        var templatesEl = root.Element("Templates");
        if (templatesEl is not null)
        {
            foreach (var tEl in templatesEl.Elements("Template"))
            {
                config.Templates.Add(new TemplateConfig
                {
                    ID = Attr(tEl, "ID"),
                    Children = ParseChildren(tEl),
                    XmlSourceElement = new XElement(tEl),
                });
            }
        }

        // Parse <WatchItem> elements
        foreach (var wiEl in root.Elements("WatchItem"))
        {
            var wi = ReadSkip(new WatchItemConfig
            {
                Tag = Attr(wiEl, "Tag"),
                Path = Attr(wiEl, "Path"),
                Filter = Attr(wiEl, "Filter", "*.*"),
                IsEnabled = !string.Equals(Attr(wiEl, "IsEnabled"), "false", StringComparison.OrdinalIgnoreCase),
                BuildNumberField = Attr(wiEl, "BuildNumberField", "BuildNumber"),
                DropLocationField = Attr(wiEl, "DropLocationField", "DropLocation"),
                BuildBasePath = Attr(wiEl, "BuildBasePath"),
                XmlSourceElement = new XElement(wiEl),
            }, wiEl);
            ReadPatch(wi, wiEl);
            foreach (var evEl in wiEl.Elements("Event"))
            {
                wi.Events.Add(ReadSkip(new EventConfig
                {
                    Type = Attr(evEl, "Type", "Renamed"),
                    ExecutionType = ParseExecMode(Attr(evEl, "ExecutionType")),
                    Children = ParseChildren(evEl),
                }, evEl));
            }
            config.WatchItems.Add(wi);
        }

        return config;
    }

    private static List<IActionNode> ParseChildren(XElement parent)
    {
        var list = new List<IActionNode>();
        foreach (var el in parent.Elements())
        {
            switch (el.Name.LocalName)
            {
                case "ActionGroup":
                    list.Add(ReadSkip(new ActionGroupConfig
                    {
                        Tag = Attr(el, "Tag"),
                        ExecutionType = ParseExecMode(Attr(el, "ExecutionType")),
                        FailAndContinue = AttrBool(el, "FailAndContinue"),
                        RunWhen = Attr(el, "RunWhen"),
                        Children = ParseChildren(el),
                    }, el));
                    break;

                case "Action":
                    list.Add(ReadSkip(new ActionConfig
                    {
                        Type = ParseActionType(Attr(el, "Type")),
                        AgentName = Attr(el, "AgentName"),
                        Command = Attr(el, "Command"),
                        Parameters = Attr(el, "Parameters"),
                        Timeout = AttrInt(el, "Timeout"),
                        PollInterval = AttrInt(el, "PollInterval", 1000),
                        FailAndContinue = AttrBool(el, "FailAndContinue"),
                        IsReboot = AttrBool(el, "IsReboot"),
                        Order = Attr(el, "Order"),
                        Tag = Attr(el, "Tag"),
                        CompletionCheckCommand = Attr(el, "CompletionCheckCommand"),
                        SecretEnv = Attr(el, "SecretEnv"),
                        CompletionPollIntervalSeconds = AttrInt(el, "CompletionPollIntervalSeconds", 30),
                        UserName = Attr(el, "UserName"),
                        Password = Attr(el, "Password"),
                        From = Attr(el, "From"),
                        To = Attr(el, "To"),
                        Cc = Attr(el, "Cc"),
                        Title = Attr(el, "Title"),
                        Body = Attr(el, "Body"),
                        Attachment = Attr(el, "Attachment"),
                        Embed = Attr(el, "Embed"),
                        LargeFilesShare = Attr(el, "LargeFilesShare"),
                        MaxRetries = AttrInt(el, "MaxRetries"),
                        RetryDelaySeconds = AttrInt(el, "RetryDelaySeconds", 10),
                        RetryBackoff = Attr(el, "RetryBackoff", "Exponential"),
                        RetryOnExitCodes = Attr(el, "RetryOnExitCodes"),
                    }, el));
                    break;

                case "Initialize":
                    list.Add(new InitializeConfig
                    {
                        Tag = Attr(el, "Tag"),
                        ParameterFile = Attr(el, "ParameterFile"),
                        Profile = Attr(el, "Profile"),
                    });
                    break;

                case "Ref":
                    list.Add(new RefConfig
                    {
                        TemplateID = Attr(el, "TemplateID"),
                        RunWhen = Attr(el, "RunWhen"),
                    });
                    break;
            }
        }
        return list;
    }

    // ── Write ──────────────────────────────────────────────────────────

    /// <summary>How many timestamped backups of a WatchList file are retained.</summary>
    public const int BackupsToKeep = 10;

    /// <summary>Suffix pattern for the rolling backups written by <see cref="Save"/>.</summary>
    internal const string BackupSuffixFormat = ".bak-yyyyMMdd-HHmmss";

    /// <summary>
    /// Copies the current file aside as <c>&lt;name&gt;.bak-yyyyMMdd-HHmmss</c> and prunes to the newest
    /// <see cref="BackupsToKeep"/>.
    /// </summary>
    /// <remarks>
    /// There is no undo in the editor, so the pre-save copy is the only way back from a bad edit.
    /// Failure here must never block the save - losing a backup is bad, losing the user's work is worse.
    /// </remarks>
    public static string? BackupExisting(string filePath, int keep = BackupsToKeep)
    {
        try
        {
            if (!File.Exists(filePath)) return null;

            var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (string.IsNullOrEmpty(dir)) return null;

            var name = Path.GetFileName(filePath);
            var backup = Path.Combine(dir,
                name + DateTime.Now.ToString(BackupSuffixFormat, CultureInfo.InvariantCulture));

            // Same-second saves would collide; make the name unique rather than clobber a backup.
            var attempt = 1;
            while (File.Exists(backup) && attempt < 100)
                backup = Path.Combine(dir,
                    name + DateTime.Now.ToString(BackupSuffixFormat, CultureInfo.InvariantCulture) + $"-{attempt++}");

            File.Copy(filePath, backup, overwrite: false);
            PruneBackups(dir, name, keep);
            return backup;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static void PruneBackups(string dir, string name, int keep)
    {
        if (keep < 0) keep = 0;

        var stale = new DirectoryInfo(dir)
            .GetFiles(name + ".bak-*")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Skip(keep);

        foreach (var f in stale)
        {
            try { f.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* next save retries */ }
        }
    }

    public static void Save(WatchListConfig config, string filePath)
    {
        BackupExisting(filePath);

        var root = new XElement("WatchList");

        if (!string.IsNullOrWhiteSpace(config.GlobalVariablesFile))
            root.Add(new XAttribute("GlobalVariablesFile", config.GlobalVariablesFile));

        foreach (var wi in config.WatchItems)
        {
            var wiEl = new XElement("WatchItem",
                new XAttribute("Path", wi.Path),
                new XAttribute("Filter", wi.Filter));
            if (!string.IsNullOrEmpty(wi.Tag))
                wiEl.Add(new XAttribute("Tag", wi.Tag));
            if (!wi.IsEnabled)
                wiEl.Add(new XAttribute("IsEnabled", "false"));
            AddIfNotEmpty(wiEl, "BuildNumberField", wi.BuildNumberField);
            AddIfNotEmpty(wiEl, "DropLocationField", wi.DropLocationField);
            AddIfNotEmpty(wiEl, "BuildBasePath", wi.BuildBasePath);
            WriteSkip(wiEl, wi);
            WritePatch(wiEl, wi);

            foreach (var ev in wi.Events)
            {
                var evEl = new XElement("Event",
                    new XAttribute("Type", ev.Type),
                    new XAttribute("ExecutionType", ev.ExecutionType.ToString()));
                WriteSkip(evEl, ev);
                WriteChildren(evEl, ev.Children);
                wiEl.Add(evEl);
            }
            root.Add(wiEl);
        }

        if (config.Templates.Count > 0)
        {
            var templatesEl = new XElement("Templates");
            foreach (var t in config.Templates)
            {
                var tEl = new XElement("Template", new XAttribute("ID", t.ID));
                WriteChildren(tEl, t.Children);
                PreserveComments(t.XmlSourceElement, tEl);
                templatesEl.Add(tEl);
            }
            root.Add(templatesEl);
        }

        var doc = new XDocument(new XDeclaration("1.0", "utf-8", null), root);
        PreserveComments(config.XmlSourceDocument, doc);
        doc.Save(filePath);
        config.XmlSourceDocument = new XDocument(doc);
    }

    private static void WriteChildren(XElement parent, List<IActionNode> children)
    {
        foreach (var child in children)
        {
            switch (child)
            {
                case ActionGroupConfig ag:
                    var agEl = new XElement("ActionGroup",
                        new XAttribute("Tag", ag.Tag),
                        new XAttribute("ExecutionType", ag.ExecutionType.ToString()));
                    if (ag.FailAndContinue) agEl.Add(new XAttribute("FailAndContinue", "true"));
                    AddIfNotEmpty(agEl, "RunWhen", ag.RunWhen);
                    WriteSkip(agEl, ag);
                    WriteChildren(agEl, ag.Children);
                    parent.Add(agEl);
                    break;

                case ActionConfig a:
                    var aEl = new XElement("Action",
                        new XAttribute("Type", a.Type.ToString()));
                    AddIfNotEmpty(aEl, "AgentName", a.AgentName);
                    AddIfNotEmpty(aEl, "Command", a.Command);
                    AddIfNotEmpty(aEl, "Parameters", a.Parameters);
                    if (a.Timeout > 0) aEl.Add(new XAttribute("Timeout", a.Timeout));
                    if (a.PollInterval != 1000) aEl.Add(new XAttribute("PollInterval", a.PollInterval));
                    if (a.FailAndContinue) aEl.Add(new XAttribute("FailAndContinue", "true"));
                    if (a.IsReboot) aEl.Add(new XAttribute("IsReboot", "true"));
                    AddIfNotEmpty(aEl, "Order", a.Order);
                    AddIfNotEmpty(aEl, "Tag", a.Tag);
                    AddIfNotEmpty(aEl, "CompletionCheckCommand", a.CompletionCheckCommand);
                    AddIfNotEmpty(aEl, "SecretEnv", a.SecretEnv);
                    if (a.CompletionPollIntervalSeconds != 30 && !string.IsNullOrEmpty(a.CompletionCheckCommand))
                        aEl.Add(new XAttribute("CompletionPollIntervalSeconds", a.CompletionPollIntervalSeconds));
                    AddIfNotEmpty(aEl, "UserName", a.UserName);
                    AddIfNotEmpty(aEl, "Password", a.Password);
                    AddIfNotEmpty(aEl, "From", a.From);
                    AddIfNotEmpty(aEl, "To", a.To);
                    AddIfNotEmpty(aEl, "Cc", a.Cc);
                    AddIfNotEmpty(aEl, "Title", a.Title);
                    AddIfNotEmpty(aEl, "Body", a.Body);
                    AddIfNotEmpty(aEl, "Attachment", a.Attachment);
                    AddIfNotEmpty(aEl, "Embed", a.Embed);
                    AddIfNotEmpty(aEl, "LargeFilesShare", a.LargeFilesShare);
                    if (a.MaxRetries > 0) aEl.Add(new XAttribute("MaxRetries", a.MaxRetries));
                    if (a.MaxRetries > 0 && a.RetryDelaySeconds != 10)
                        aEl.Add(new XAttribute("RetryDelaySeconds", a.RetryDelaySeconds));
                    if (a.MaxRetries > 0 && !string.Equals(a.RetryBackoff, "Exponential", StringComparison.OrdinalIgnoreCase))
                        aEl.Add(new XAttribute("RetryBackoff", a.RetryBackoff));
                    AddIfNotEmpty(aEl, "RetryOnExitCodes", a.RetryOnExitCodes);
                    WriteSkip(aEl, a);
                    parent.Add(aEl);
                    break;

                case InitializeConfig init:
                    var initEl = new XElement("Initialize",
                        new XAttribute("Tag", init.Tag),
                        new XAttribute("ParameterFile", init.ParameterFile));
                    AddIfNotEmpty(initEl, "Profile", init.Profile);
                    parent.Add(initEl);
                    break;

                case RefConfig r:
                    var refEl = new XElement("Ref", new XAttribute("TemplateID", r.TemplateID));
                    AddIfNotEmpty(refEl, "RunWhen", r.RunWhen);
                    parent.Add(refEl);
                    break;
            }
        }
    }

    // ── Single WatchItem serialization (for XML Editor dialog) ────────

    public static string SerializeWatchItem(WatchItemConfig wi)
    {
        // Build all attributes up front — AddFirst throws for XAttribute
        var attrs = new List<object>();
        if (!string.IsNullOrEmpty(wi.Tag))
            attrs.Add(new XAttribute("Tag", wi.Tag));
        attrs.Add(new XAttribute("Path", wi.Path));
        attrs.Add(new XAttribute("Filter", wi.Filter));
        if (!wi.IsEnabled)
            attrs.Add(new XAttribute("IsEnabled", "false"));

        var wiEl = new XElement("WatchItem", attrs.ToArray());
        AddIfNotEmpty(wiEl, "BuildNumberField", wi.BuildNumberField);
        AddIfNotEmpty(wiEl, "DropLocationField", wi.DropLocationField);
        AddIfNotEmpty(wiEl, "BuildBasePath", wi.BuildBasePath);
        WriteSkip(wiEl, wi);
        WritePatch(wiEl, wi);

        foreach (var ev in wi.Events)
        {
            var evEl = new XElement("Event",
                new XAttribute("Type", ev.Type),
                new XAttribute("ExecutionType", ev.ExecutionType.ToString()));
            WriteSkip(evEl, ev);
            WriteChildren(evEl, ev.Children);
            wiEl.Add(evEl);
        }
        PreserveComments(wi.XmlSourceElement, wiEl);
        return wiEl.ToString(SaveOptions.None);
    }

    public static WatchItemConfig? DeserializeWatchItem(string xml)
    {
        var wiEl = XElement.Parse(xml);
        if (wiEl.Name.LocalName != "WatchItem") return null;

        var wi = ReadSkip(new WatchItemConfig
        {
            Tag = Attr(wiEl, "Tag"),
            Path = Attr(wiEl, "Path"),
            Filter = Attr(wiEl, "Filter", "*.*"),
            IsEnabled = !string.Equals(Attr(wiEl, "IsEnabled"), "false", StringComparison.OrdinalIgnoreCase),
            BuildNumberField = Attr(wiEl, "BuildNumberField", "BuildNumber"),
            DropLocationField = Attr(wiEl, "DropLocationField", "DropLocation"),
            BuildBasePath = Attr(wiEl, "BuildBasePath"),
            XmlSourceElement = new XElement(wiEl),
        }, wiEl);
        ReadPatch(wi, wiEl);
        foreach (var evEl in wiEl.Elements("Event"))
        {
            wi.Events.Add(ReadSkip(new EventConfig
            {
                Type = Attr(evEl, "Type", "Renamed"),
                ExecutionType = ParseExecMode(Attr(evEl, "ExecutionType")),
                Children = ParseChildren(evEl),
            }, evEl));
        }
        return wi;
    }

    // ── Template list serialization (for Template XML Editor dialog) ──

    public static string SerializeTemplateList(List<TemplateConfig> templates)
    {
        var templatesEl = new XElement("Templates");
        foreach (var t in templates)
        {
            var tEl = new XElement("Template", new XAttribute("ID", t.ID));
            WriteChildren(tEl, t.Children);
            PreserveComments(t.XmlSourceElement, tEl);
            templatesEl.Add(tEl);
        }
        return templatesEl.ToString(SaveOptions.None);
    }

    public static List<TemplateConfig>? DeserializeTemplateList(string xml)
    {
        var root = XElement.Parse(xml);
        if (root.Name.LocalName != "Templates") return null;

        var templates = new List<TemplateConfig>();
        foreach (var tEl in root.Elements("Template"))
        {
            templates.Add(new TemplateConfig
            {
                ID = Attr(tEl, "ID"),
                Children = ParseChildren(tEl),
                XmlSourceElement = new XElement(tEl),
            });
        }
        return templates;
    }

    // ── Full WatchList serialization (for inline XML editor) ───────────

    public static string SerializeWatchList(WatchListConfig config)
    {
        var root = new XElement("WatchList");

        if (!string.IsNullOrWhiteSpace(config.GlobalVariablesFile))
            root.Add(new XAttribute("GlobalVariablesFile", config.GlobalVariablesFile));

        foreach (var wi in config.WatchItems)
        {
            var wiEl = new XElement("WatchItem",
                new XAttribute("Path", wi.Path),
                new XAttribute("Filter", wi.Filter));
            if (!string.IsNullOrEmpty(wi.Tag))
                wiEl.Add(new XAttribute("Tag", wi.Tag));
            if (!wi.IsEnabled)
                wiEl.Add(new XAttribute("IsEnabled", "false"));
            AddIfNotEmpty(wiEl, "BuildNumberField", wi.BuildNumberField);
            AddIfNotEmpty(wiEl, "DropLocationField", wi.DropLocationField);
            AddIfNotEmpty(wiEl, "BuildBasePath", wi.BuildBasePath);
            WriteSkip(wiEl, wi);
            WritePatch(wiEl, wi);

            foreach (var ev in wi.Events)
            {
                var evEl = new XElement("Event",
                    new XAttribute("Type", ev.Type),
                    new XAttribute("ExecutionType", ev.ExecutionType.ToString()));
                WriteSkip(evEl, ev);
                WriteChildren(evEl, ev.Children);
                wiEl.Add(evEl);
            }
            root.Add(wiEl);
        }

        if (config.Templates.Count > 0)
        {
            var templatesEl = new XElement("Templates");
            foreach (var t in config.Templates)
            {
                var tEl = new XElement("Template", new XAttribute("ID", t.ID));
                WriteChildren(tEl, t.Children);
                PreserveComments(t.XmlSourceElement, tEl);
                templatesEl.Add(tEl);
            }
            root.Add(templatesEl);
        }

        var doc = new XDocument(root);
        PreserveComments(config.XmlSourceDocument, doc);
        return doc.ToString(SaveOptions.None);
    }

    public static WatchListConfig? DeserializeWatchList(string xml)
    {
        var root = XElement.Parse(xml);
        if (root.Name.LocalName != "WatchList") return null;

        var config = new WatchListConfig { XmlSourceDocument = XDocument.Parse(xml, LoadOptions.PreserveWhitespace) };
        config.GlobalVariablesFile = Attr(root, "GlobalVariablesFile");

        var templatesEl = root.Element("Templates");
        if (templatesEl is not null)
        {
            foreach (var tEl in templatesEl.Elements("Template"))
            {
                config.Templates.Add(new TemplateConfig
                {
                    ID = Attr(tEl, "ID"),
                    Children = ParseChildren(tEl),
                    XmlSourceElement = new XElement(tEl),
                });
            }
        }

        foreach (var wiEl in root.Elements("WatchItem"))
        {
            var wi = ReadSkip(new WatchItemConfig
            {
                Tag = Attr(wiEl, "Tag"),
                Path = Attr(wiEl, "Path"),
                Filter = Attr(wiEl, "Filter", "*.*"),
                BuildNumberField = Attr(wiEl, "BuildNumberField", "BuildNumber"),
                DropLocationField = Attr(wiEl, "DropLocationField", "DropLocation"),
                BuildBasePath = Attr(wiEl, "BuildBasePath"),
                IsEnabled = !string.Equals(Attr(wiEl, "IsEnabled"), "false", StringComparison.OrdinalIgnoreCase),
                XmlSourceElement = new XElement(wiEl),
            }, wiEl);
            ReadPatch(wi, wiEl);
            foreach (var evEl in wiEl.Elements("Event"))
            {
                wi.Events.Add(ReadSkip(new EventConfig
                {
                    Type = Attr(evEl, "Type", "Renamed"),
                    ExecutionType = ParseExecMode(Attr(evEl, "ExecutionType")),
                    Children = ParseChildren(evEl),
                }, evEl));
            }
            config.WatchItems.Add(wi);
        }

        return config;
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    /// <summary>
    /// Phase 3.22: scans the document once for deprecated install-log attributes
    /// and emits a single warning into <see cref="WatchListConfig.LoadWarnings"/>.
    /// The attributes have been removed from the model (see <c>WatchListConfig.cs</c>)
    /// and will be silently dropped on the next save; this notice gives users
    /// a chance to migrate their workflow before that happens.
    /// </summary>
    private static void DetectDeprecatedAttributes(XElement root, WatchListConfig config)
    {
        // Names retired when the InstallLog feature was removed.
        var deprecated = new[] { "EnableInstallLog", "InstallLogPollSeconds", "InstallLogRoot" };

        var hits = root.Descendants("Action")
            .SelectMany(a => deprecated.Where(name => a.Attribute(name) is not null))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (hits.Count == 0) return;

        config.LoadWarnings.Add(
            $"Deprecated attribute(s) on <Action>: {string.Join(", ", hits)}. " +
            "These were removed with the InstallLog feature and will be dropped on the next save.");
    }

    private static string Attr(XElement el, string name, string def = "")
        => el.Attribute(name)?.Value?.Trim() ?? def;

    /// <summary>Patch attributes are optional: absent means no patch, so older files load unchanged.</summary>
    private static void ReadPatch(WatchItemConfig wi, XElement el)
    {
        wi.PatchEnabled = AttrBool(el, "PatchEnabled");
        wi.PatchBuildsField = Attr(el, "PatchBuildsField");
        wi.PatchBuildBasePath = Attr(el, "PatchBuildBasePath");
    }

    /// <summary>
    /// Written only when used, so a WatchList with no patch round-trips byte-identically. Once any patch value is
    /// set, PatchEnabled is written explicitly so unticking reads back as "false" rather than vanishing.
    /// </summary>
    private static void WritePatch(XElement el, WatchItemConfig wi)
    {
        var used = wi.PatchEnabled
                   || !string.IsNullOrEmpty(wi.PatchBuildsField)
                   || !string.IsNullOrEmpty(wi.PatchBuildBasePath);
        if (!used) return;
        el.Add(new XAttribute("PatchEnabled", wi.PatchEnabled ? "true" : "false"));
        AddIfNotEmpty(el, "PatchBuildsField", wi.PatchBuildsField);
        AddIfNotEmpty(el, "PatchBuildBasePath", wi.PatchBuildBasePath);
    }

    /// <summary>
    /// Reads skip/comment state. Absent attributes mean "not skipped, no comment", so a WatchList written by
    /// an older build loads unchanged with no warning and no migration step.
    /// </summary>
    private static T ReadSkip<T>(T node, XElement el) where T : ISkippableNode
    {
        node.Skip = AttrBool(el, "Skip");
        node.SkipReason = NullIfBlank(Attr(el, "SkipReason"));
        node.SkippedBy = NullIfBlank(Attr(el, "SkippedBy"));
        node.SkippedAtUtc = DateTimeOffset.TryParse(
            Attr(el, "SkippedAtUtc"),
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind,
            out var skippedAt) ? skippedAt : null;
        node.Comment = NullIfBlank(el.Element("Comment")?.Value);
        return node;
    }

    /// <summary>
    /// Writes skip/comment state only when set, so a file with nothing skipped round-trips byte-identically
    /// rather than gaining noise on every save.
    /// </summary>
    private static void WriteSkip(XElement el, ISkippableNode node)
    {
        if (node.Skip) el.Add(new XAttribute("Skip", "true"));
        AddIfNotEmpty(el, "SkipReason", node.SkipReason ?? "");
        AddIfNotEmpty(el, "SkippedBy", node.SkippedBy ?? "");
        if (node.SkippedAtUtc is { } at)
            el.Add(new XAttribute("SkippedAtUtc", at.ToString("O", System.Globalization.CultureInfo.InvariantCulture)));
        if (!string.IsNullOrWhiteSpace(node.Comment))
            el.Add(new XElement("Comment", node.Comment));
    }

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool AttrBool(XElement el, string name)
        => string.Equals(Attr(el, name), "true", StringComparison.OrdinalIgnoreCase);

    private static int AttrInt(XElement el, string name, int def = 0)
        => int.TryParse(Attr(el, name), out var v) ? v : def;

    private static ExecutionMode ParseExecMode(string val)
        => string.Equals(val, "Parallel", StringComparison.OrdinalIgnoreCase)
            ? ExecutionMode.Parallel : ExecutionMode.Sequential;

    private static ActionType ParseActionType(string val) => val switch
    {
        "RunRemoteCommand" => ActionType.RunRemoteCommand,
        "SendMail" => ActionType.SendMail,
        _ => ActionType.RunCommand,
    };

    private static void AddIfNotEmpty(XElement el, string name, string val)
    {
        if (!string.IsNullOrEmpty(val))
            el.Add(new XAttribute(name, val));
    }

    private static void PreserveComments(XElement? source, XElement target)
    {
        if (source is null) return;

        foreach (var comment in source.Nodes().OfType<XComment>())
        {
            var nextSource = comment.NodesAfterSelf().OfType<XElement>().FirstOrDefault();
            var nextTarget = nextSource is null ? null : FindMatchingElement(source, nextSource, target);
            if (nextTarget is not null)
            {
                nextTarget.AddBeforeSelf(new XComment(comment.Value));
                continue;
            }

            var previousSource = comment.NodesBeforeSelf().OfType<XElement>().LastOrDefault();
            var previousTarget = previousSource is null ? null : FindMatchingElement(source, previousSource, target);
            if (previousTarget is not null)
                previousTarget.AddAfterSelf(new XComment(comment.Value));
            else
                target.Add(new XComment(comment.Value));
        }

        foreach (var sourceChild in source.Elements())
        {
            var targetChild = FindMatchingElement(source, sourceChild, target);
            if (targetChild is not null)
                PreserveComments(sourceChild, targetChild);
        }
    }

    private static void PreserveComments(XDocument? source, XDocument target)
    {
        if (source?.Root is null || target.Root is null) return;

        var beforeRoot = source.Nodes().TakeWhile(node => node is not XElement)
            .OfType<XComment>().Select(comment => new XComment(comment.Value)).ToList();
        foreach (var comment in beforeRoot.AsEnumerable().Reverse())
            target.Root.AddBeforeSelf(comment);

        foreach (var comment in source.Root.NodesAfterSelf().OfType<XComment>())
            target.Root.AddAfterSelf(new XComment(comment.Value));

        PreserveComments(source.Root, target.Root);
    }

    private static XElement? FindMatchingElement(XElement sourceParent, XElement sourceChild, XElement targetParent)
    {
        var key = ElementKey(sourceChild);
        if (key is not null)
        {
            var match = targetParent.Elements(sourceChild.Name)
                .FirstOrDefault(candidate => ElementKey(candidate) == key);
            if (match is not null) return match;
        }

        var ordinal = sourceParent.Elements(sourceChild.Name)
            .TakeWhile(candidate => !ReferenceEquals(candidate, sourceChild)).Count();
        return targetParent.Elements(sourceChild.Name).Skip(ordinal).FirstOrDefault();
    }

    private static string? ElementKey(XElement element)
    {
        foreach (var attributeName in new[] { "Tag", "Type", "ID", "TemplateID", "Path" })
            if (element.Attribute(attributeName) is { } attribute)
                return $"{attributeName}:{attribute.Value}";
        return null;
    }

    // ═══════════════════════════════════════════════════════════════════
    // Partial serialization — export/import selected items
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>
    /// Serializes a subset of WatchItems (and optionally their referenced Templates)
    /// to a standalone &lt;WatchList&gt; XML string that can be re-imported.
    /// </summary>
    public static string SerializeWatchItemsToXml(
        List<WatchItemConfig> items,
        List<TemplateConfig>? referencedTemplates = null)
    {
        var root = new XElement("WatchList");

        foreach (var wi in items)
        {
            var wiEl = BuildWatchItemElement(wi);
            root.Add(wiEl);
        }

        if (referencedTemplates is { Count: > 0 })
        {
            var templatesEl = new XElement("Templates");
            foreach (var t in referencedTemplates)
            {
                var tEl = new XElement("Template", new XAttribute("ID", t.ID));
                WriteChildren(tEl, t.Children);
                templatesEl.Add(tEl);
            }
            root.Add(templatesEl);
        }

        return new XDocument(new XDeclaration("1.0", "utf-8", null), root)
            .ToString(SaveOptions.None);
    }

    /// <summary>
    /// Serializes a list of Templates to a standalone &lt;WatchList&gt; XML string.
    /// </summary>
    public static string SerializeTemplatesToXml(List<TemplateConfig> templates)
    {
        var root = new XElement("WatchList");
        var templatesEl = new XElement("Templates");
        foreach (var t in templates)
        {
            var tEl = new XElement("Template", new XAttribute("ID", t.ID));
            WriteChildren(tEl, t.Children);
            templatesEl.Add(tEl);
        }
        root.Add(templatesEl);
        return new XDocument(new XDeclaration("1.0", "utf-8", null), root)
            .ToString(SaveOptions.None);
    }

    /// <summary>
    /// Parses WatchItems and any bundled Templates from a standalone XML string.
    /// Accepts both full &lt;WatchList&gt; documents and single &lt;WatchItem&gt; fragments.
    /// </summary>
    public static (List<WatchItemConfig> Items, List<TemplateConfig> Templates)
        ParseWatchItemsFromXml(string xml)
    {
        var root = XElement.Parse(xml);

        // Handle a single <WatchItem> element directly
        if (root.Name.LocalName == "WatchItem")
        {
            var single = ParseSingleWatchItemElement(root);
            return (new List<WatchItemConfig> { single }, []);
        }

        var items = root.Elements("WatchItem")
            .Select(ParseSingleWatchItemElement)
            .ToList();

        var templates = root.Element("Templates")?.Elements("Template")
            .Select(tEl => new TemplateConfig
            {
                ID = Attr(tEl, "ID"),
                Children = ParseChildren(tEl),
                XmlSourceElement = new XElement(tEl),
            }).ToList() ?? [];

        return (items, templates);
    }

    /// <summary>
    /// Parses Templates from a standalone XML string.
    /// Accepts &lt;WatchList&gt; with &lt;Templates&gt; or bare &lt;Templates&gt; element.
    /// </summary>
    public static List<TemplateConfig> ParseTemplatesFromXml(string xml)
    {
        var root = XElement.Parse(xml);

        // Bare <Templates> root
        if (root.Name.LocalName == "Templates")
            return root.Elements("Template")
                .Select(tEl => new TemplateConfig
                {
                    ID = Attr(tEl, "ID"),
                    Children = ParseChildren(tEl),
                }).ToList();

        // <WatchList> with nested <Templates>
        return root.Element("Templates")?.Elements("Template")
            .Select(tEl => new TemplateConfig
            {
                ID = Attr(tEl, "ID"),
                Children = ParseChildren(tEl),
                XmlSourceElement = new XElement(tEl),
            }).ToList() ?? [];
    }

    // ═══════════════════════════════════════════════════════════════════
    // Template dependency detection
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>
    /// Collects all Ref TemplateID values referenced by a WatchItem,
    /// so export can bundle the necessary Templates.
    /// </summary>
    public static HashSet<string> CollectRefTemplateIds(WatchItemConfig item)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectRefs(item.Events.SelectMany(e => e.Children), ids);
        return ids;
    }

    private static void CollectRefs(IEnumerable<IActionNode> nodes, HashSet<string> ids)
    {
        foreach (var node in nodes)
        {
            if (node is RefConfig r && !string.IsNullOrEmpty(r.TemplateID))
                ids.Add(r.TemplateID);
            if (node is ActionGroupConfig g)
                CollectRefs(g.Children, ids);
        }
    }

    // ── Internal element builders (shared by multiple serializers) ────

    private static XElement BuildWatchItemElement(WatchItemConfig wi)
    {
        var attrs = new List<object>();
        if (!string.IsNullOrEmpty(wi.Tag))
            attrs.Add(new XAttribute("Tag", wi.Tag));
        attrs.Add(new XAttribute("Path", wi.Path));
        attrs.Add(new XAttribute("Filter", wi.Filter));

        var wiEl = new XElement("WatchItem", attrs.ToArray());
        AddIfNotEmpty(wiEl, "BuildNumberField", wi.BuildNumberField);
        AddIfNotEmpty(wiEl, "DropLocationField", wi.DropLocationField);
        WriteSkip(wiEl, wi);
        WritePatch(wiEl, wi);

        foreach (var ev in wi.Events)
        {
            var evEl = new XElement("Event",
                new XAttribute("Type", ev.Type),
                new XAttribute("ExecutionType", ev.ExecutionType.ToString()));
            WriteSkip(evEl, ev);
            WriteChildren(evEl, ev.Children);
            wiEl.Add(evEl);
        }
        return wiEl;
    }

    private static WatchItemConfig ParseSingleWatchItemElement(XElement wiEl)
    {
        var wi = ReadSkip(new WatchItemConfig
        {
            Tag = Attr(wiEl, "Tag"),
            Path = Attr(wiEl, "Path"),
            Filter = Attr(wiEl, "Filter", "*.*"),
            BuildNumberField = Attr(wiEl, "BuildNumberField", "BuildNumber"),
            DropLocationField = Attr(wiEl, "DropLocationField", "DropLocation"),
            BuildBasePath = Attr(wiEl, "BuildBasePath"),
            IsEnabled = !string.Equals(Attr(wiEl, "IsEnabled"), "false", StringComparison.OrdinalIgnoreCase),
            XmlSourceElement = new XElement(wiEl),
        }, wiEl);
        ReadPatch(wi, wiEl);
        foreach (var evEl in wiEl.Elements("Event"))
        {
            wi.Events.Add(ReadSkip(new EventConfig
            {
                Type = Attr(evEl, "Type", "Renamed"),
                ExecutionType = ParseExecMode(Attr(evEl, "ExecutionType")),
                Children = ParseChildren(evEl),
            }, evEl));
        }
        return wi;
    }
}

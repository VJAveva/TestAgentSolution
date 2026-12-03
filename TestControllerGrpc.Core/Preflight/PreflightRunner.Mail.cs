using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Core.Preflight;

public sealed partial class PreflightRunner
{
    /// <summary>
    /// SendMail steps, checked with the sender's own parser (<see cref="MailLists"/>): an invalid address in From, To
    /// or Cc FAILs (the mail would not be sent); an attachment or embed that is not there WARNs, unless an earlier step
    /// names its folder and so will create it. Unresolved tokens are left to the Token resolution check.
    /// </summary>
    private void CheckMail(PreflightRequest request, PipelineExecutionContext ctx, PreflightReport report)
    {
        var actions = ActionsWithRunWhen(request).Select(a => a.Action).ToList();
        for (var i = 0; i < actions.Count; i++)
        {
            if (actions[i].Type != ActionType.SendMail) continue;
            var mail = ParameterResolver.ResolveAction(actions[i], ctx);
            var name = $"Mail '{(string.IsNullOrWhiteSpace(actions[i].Tag) ? "SendMail" : actions[i].Tag)}'";

            var bad = new List<string>();
            foreach (var (field, value) in new[] { ("From", mail.From), ("To", mail.To), ("Cc", mail.Cc) })
                foreach (var r in MailLists.Recipients(value).Where(r => !r.IsValid && !r.Text.Contains("[_", StringComparison.Ordinal)))
                    bad.Add($"{field} '{r.Text}' is {r.Problem}");
            if (MailLists.Split(mail.To).Count == 0) bad.Add("To has no recipient");

            if (bad.Count > 0)
            {
                report.Checks.Add(new PreflightCheck(PreflightGroups.Settings, name, PreflightStatus.Fail,
                    string.Join("; ", bad) + ".", "Fix the address in the step or in the parameter that supplies it; separate several with , or ;."));
                continue;
            }

            var recipients = MailLists.Recipients(mail.To).Count + MailLists.Recipients(mail.Cc).Count;
            report.Checks.Add(new PreflightCheck(PreflightGroups.Settings, name, PreflightStatus.Pass,
                $"{recipients} recipient{(recipients == 1 ? "" : "s")}."));

            if (request.StaticOnly) continue;
            var produced = MailLists.ProducedFolders(actions.Take(i).SelectMany(a =>
            {
                var r = ParameterResolver.ResolveAction(a, ctx);
                return new[] { r.Command, r.Parameters };
            }));
            CheckMailFiles(report, name, "Attachment", mail.Attachment, produced);
            CheckMailFiles(report, name, "Embed", mail.Embed, produced);
        }
    }

    private void CheckMailFiles(PreflightReport report, string mail, string field, string value, IReadOnlyCollection<string> produced)
    {
        foreach (var f in MailLists.InspectFiles(value, Probe, produced))
        {
            var row = $"{mail} {field} '{Path.GetFileName(f.Path)}'";
            switch (f.State)
            {
                case MailFileState.Found:
                    report.Checks.Add(new PreflightCheck(PreflightGroups.ControllerFiles, row, PreflightStatus.Pass, $"'{f.Path}' exists."));
                    break;
                case MailFileState.WillBeCreated:
                    report.Checks.Add(new PreflightCheck(PreflightGroups.ControllerFiles, row, PreflightStatus.Info,
                        $"'{f.Path}' is not there yet; an earlier step in this run writes to its folder."));
                    break;
                case MailFileState.Denied:
                    report.Checks.Add(new PreflightCheck(PreflightGroups.ControllerFiles, row, PreflightStatus.Warn,
                        $"'{f.Path}' could not be checked - {_fs.Identity} is denied access."));
                    break;
                case MailFileState.NotFound:
                    report.Checks.Add(new PreflightCheck(PreflightGroups.ControllerFiles, row, PreflightStatus.Warn,
                        $"'{f.Path}' not found; the mail step will fail if it is still missing.",
                        "Check the path, or let an earlier step create it."));
                    break;
            }
        }
    }

    private MailFileProbe Probe(string path) => _fs.CheckFile(path) switch
    {
        PathAccess.Exists => new MailFileProbe(true, null),
        PathAccess.Denied => new MailFileProbe(false, null, Denied: true),
        _ => new MailFileProbe(false, null),
    };
}

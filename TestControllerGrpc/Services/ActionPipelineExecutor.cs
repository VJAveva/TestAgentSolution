using System.IO;
using System.Net.Mail;
using System.Net.Mime;
using Microsoft.Extensions.Logging;
using TestControllerGrpc.Models;

namespace TestControllerGrpc.Services;

/// <summary>
/// WPF host pipeline executor. After the Phase 2.16 spike this class is a
/// thin host shell: orchestration (sequential/parallel children, session
/// tracking, snapshot isolation, retry-failed, Initialize/Ref handling,
/// event firing) lives in <see cref="PipelineExecutorBase"/>. Host-specific
/// responsibilities kept here:
/// <list type="bullet">
///   <item>Smart-retry dispatch via <see cref="IAgentGrpcDispatcher"/>.</item>
///   <item>SendMail (SMTP, attachments, embedded HTML, LargeFilesShare links).</item>
///   <item><c>[ResultsEmail]</c> token expansion via the WPF-only TRX parsing
///     and HTML report generator.</item>
/// </list>
/// </summary>
public sealed class ActionPipelineExecutor : PipelineExecutorBase
{
    private readonly IAgentGrpcDispatcher _dispatcher;
    private readonly TrxResultsParser _parser;
    private readonly BuildResultsAggregator _aggregator;
    private readonly BuildReportHtmlGenerator _htmlGenerator;
    private readonly BuildResultsConfig _config;

    public ActionPipelineExecutor(
        IAgentGrpcDispatcher dispatcher,
        ExecutionSessionManager sessionManager,
        ILogger<ActionPipelineExecutor> logger,
        TrxResultsParser parser,
        BuildResultsAggregator aggregator,
        BuildReportHtmlGenerator htmlGenerator,
        BuildResultsConfig config,
        TestControllerGrpc.Locking.ILockRegistry? lockRegistry = null)
        : base(sessionManager, logger, lockRegistry)
    {
        _dispatcher = dispatcher;
        _parser = parser;
        _aggregator = aggregator;
        _htmlGenerator = htmlGenerator;
        _config = config;
        CreateSmtpClient = () => new SmtpClient(_config.SmtpServer, _config.SmtpPort) { UseDefaultCredentials = true };
    }

    /// <summary>Tests swap in a pickup-folder client to see the mail exactly as it went out.</summary>
    internal Func<SmtpClient> CreateSmtpClient { get; init; }

    // ?? Action execution with smart retry ??????????????????????????????

    protected override async Task<bool> ExecuteActionAsync(
        ActionConfig action, PipelineExecutionContext ctx, CancellationToken ct)
    {
        var resolved = ParameterResolver.ResolveAction(action, ctx);
        int maxAttempts = 1 + Math.Max(0, action.MaxRetries);
        int delaySeconds = Math.Max(1, action.RetryDelaySeconds > 0 ? action.RetryDelaySeconds : 10);
        bool isExponential = !string.Equals(action.RetryBackoff, "Fixed", StringComparison.OrdinalIgnoreCase);
        var retryExitCodes = ParseRetryExitCodes(action.RetryOnExitCodes);

        ActionResult result = new ActionResult(false, -1, "Not executed");

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (ct.IsCancellationRequested) break;

            if (attempt > 1)
            {
                int currentDelay = isExponential
                    ? delaySeconds * (int)Math.Pow(2, attempt - 2)
                    : delaySeconds;

                // Cap at 5 minutes max
                currentDelay = Math.Min(currentDelay, 300);

                Log("Retry", $"Attempt {attempt}/{maxAttempts} in {currentDelay}s " +
                    $"(backoff={action.RetryBackoff}, last exit={result.ExitCode})");

                try { await Task.Delay(currentDelay * 1000, ct); }
                catch (TaskCanceledException) { break; }
            }

            switch (action.Type)
            {
                case ActionType.RunRemoteCommand:
                    if (attempt == 1)
                        Log("Action", $"RunRemoteCommand \u2192 {resolved.AgentName}: {resolved.Command} {resolved.Parameters}");
                    else
                        Log("Retry", $"RunRemoteCommand \u2192 {resolved.AgentName} (attempt {attempt})");
                    result = await _dispatcher.ExecuteRemoteCommandAsync(action, ctx, ct);
                    break;

                case ActionType.RunCommand:
                    if (attempt == 1)
                        Log("Action", $"RunCommand (local): {SecurityRedactor.RedactCommandLine(resolved.Command, resolved.Parameters)}");
                    else
                        Log("Retry", $"RunCommand (local) (attempt {attempt})");
                    result = await _dispatcher.ExecuteLocalCommandAsync(action, ctx, ct);
                    break;

                case ActionType.SendMail:
                    Log("Action", $"SendMail: To={resolved.To}, Title={resolved.Title}");
                    result = ExecuteSendMail(resolved, ctx);
                    break;

                default:
                    result = new ActionResult(false, -1, $"Unknown type: {action.Type}");
                    break;
            }

            if (AcceptsResult(result, ctx))
            {
                if (attempt > 1)
                    Log("Retry", $"\u2713 Succeeded on attempt {attempt} of {maxAttempts}");
                else
                    Log("Action", $"\u2713 Success (exit={result.ExitCode})");
                return true;
            }

            // Check if we should retry this specific failure
            if (attempt < maxAttempts && ShouldRetry(result, retryExitCodes))
            {
                var agentCtx = string.IsNullOrEmpty(resolved.AgentName) ? "Controller" : resolved.AgentName;
                Log("Action", $"\u2717 Failed on {agentCtx} (exit={result.ExitCode}): {result.ErrorMessage} \u2014 will retry");
                continue;
            }

            break;
        }

        // All attempts exhausted
        {
            var agentInfo = string.IsNullOrEmpty(resolved.AgentName) ? "Controller" : resolved.AgentName;
            var cmdInfo = $"{resolved.Command} {resolved.Parameters}".Trim();
            if (cmdInfo.Length > 120) cmdInfo = cmdInfo[..120] + "\u2026";

            // Coalesce the failure header + exit code + error into ONE structured
            // entry so a single run failure is one queryable line, not three
            // fragmented ones. The agent and action are carried as distinct
            // fields (not overloaded into the category).
            var attemptsNote = maxAttempts > 1 ? $" after {maxAttempts} attempts" : "";
            Log("Action",
                $"\u2717 FAILED on {agentInfo}{attemptsNote}: {cmdInfo} (exit {result.ExitCode}): {result.ErrorMessage}",
                ctx,
                severity: "Error",
                agentName: agentInfo,
                action: string.IsNullOrEmpty(resolved.Tag) ? null : resolved.Tag,
                exception: result.ErrorMessage);
        }

        OnNodeFailed(action, result.ExitCode, result.ErrorMessage);
        // The step failed. FailAndContinue is applied by the caller, which decides whether the run goes on.
        return false;
    }

    /// <summary>Determines if a failed result should be retried based on exit code filters.</summary>
    private static bool ShouldRetry(ActionResult result, HashSet<int>? retryExitCodes)
    {
        if (retryExitCodes == null || retryExitCodes.Count == 0)
            return true;
        return retryExitCodes.Contains(result.ExitCode);
    }

    /// <summary>Parses comma-separated exit codes. Returns null if empty (= retry all).</summary>
    private static HashSet<int>? ParseRetryExitCodes(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return null;
        var codes = new HashSet<int>();
        foreach (var part in spec.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part, out int code))
                codes.Add(code);
        }
        return codes.Count > 0 ? codes : null;
    }

    // ?? SendMail ???????????????????????????????????????????????????????

    /// <summary>
    /// Sends a notification email via SMTP with support for:
    ///   - Comma-separated attachment paths ? copied to LargeFilesShare and linked in body
    ///   - Comma-separated embed file paths ? inlined as HTML body content
    ///   - Files exceeding 500 KB are also redirected to LargeFilesShare as links
    ///   - [ResultsEmail] token in Body ? auto-generates HTML email from parsed .trx results
    /// </summary>
    private ActionResult ExecuteSendMail(ActionConfig resolved, PipelineExecutionContext ctx)
    {
        // Same parser as the editor and pre-flight: what they show is what is sent.
        var (composed, problem) = MailLists.CreateMessage(resolved);
        if (composed is null)
        {
            Log("SendMail", $"\u2717 {problem}");
            return new ActionResult(false, -1, problem!);
        }
        using var message = composed;

        // A missing report must not cost the team the mail: send what exists and say what is missing.
        var missing = MailDiagnostics.MissingPaths(resolved.Attachment, resolved.Embed);
        var missingNote = missing.Count == 0 ? null : $"Missing files: {string.Join("; ", missing)}";
        if (missingNote is not null)
            Log("SendMail", $"\u26A0 Sending anyway - {missingNote}");

        var attached = new List<FileInfo>();
        try
        {
            using var smtpClient = CreateSmtpClient();

            var body = resolved.Body ?? "";
            int linkCount = 0;
            bool isHtml = false;

            // ?? [ResultsEmail] token ? auto-generate HTML email from .trx results ??
            if (body.Contains("[ResultsEmail]"))
            {
                try
                {
                    var resultsPath = ctx.Parameters.GetValueOrDefault("_ResultsPath")
                        ?? ctx.Parameters.GetValueOrDefault("ResultsPath")
                        ?? "";
                    if (string.IsNullOrWhiteSpace(resultsPath))
                        resultsPath = resolved.Parameters; // fallback: use Parameters field as results path

                    if (!string.IsNullOrWhiteSpace(resultsPath) && Directory.Exists(resultsPath))
                    {
                        var buildNode = _parser.ParseBuildFolder(resultsPath);
                        buildNode = _aggregator.EvaluateBuildHealth(buildNode);

                        var product = ctx.Parameters.GetValueOrDefault("_Product")
                            ?? ctx.Parameters.GetValueOrDefault("Product")
                            ?? "AVEVA System Platform";
                        var machine = Environment.MachineName;
                        var buildPath = resultsPath;
                        var reportLink = ctx.Parameters.GetValueOrDefault("_ReportLink")
                            ?? ctx.Parameters.GetValueOrDefault("ReportLink")
                            ?? "";
                        var component = ctx.Parameters.GetValueOrDefault("_Component")
                            ?? ctx.Parameters.GetValueOrDefault("Component")
                            ?? "";
                        var testType = ctx.Parameters.GetValueOrDefault("_TestType")
                            ?? ctx.Parameters.GetValueOrDefault("TestType")
                            ?? "";

                        body = _htmlGenerator.GenerateEmailHtml(buildNode, product, machine, buildPath, reportLink, component, testType);
                        isHtml = true;
                        Log("SendMail", $"Generated results email from: {resultsPath} ({buildNode.TotalTests} tests, {buildNode.PassRate:F1}% pass rate)");
                    }
                    else
                    {
                        Log("SendMail", $"\u26A0 [ResultsEmail] token found but results path not found or empty: '{resultsPath}'");
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "SendMail: Failed to generate results email");
                    Log("SendMail", $"\u26A0 Failed to generate results email: {ex.Message} \u2014 falling back to plain body");
                }
            }

            // ?? Attachments ? copy to LargeFilesShare and add links ????
            if (!string.IsNullOrWhiteSpace(resolved.Attachment))
            {
                body += Environment.NewLine + "---LINKS---:";

                foreach (var att in MailDiagnostics.SplitPaths(resolved.Attachment))
                {
                    if (!File.Exists(att))
                    {
                        _logger.LogWarning("SendMail: Attachment file not found: {Path}", att);
                        Log("SendMail", $"\u26A0 Attachment file not found: {att}");
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(resolved.LargeFilesShare))
                    {
                        var accessibleLocation = Path.Combine(resolved.LargeFilesShare, Path.GetFileName(att));
                        try
                        {
                            File.Copy(att, accessibleLocation, overwrite: true);
                            body += Environment.NewLine + $"Link {linkCount++}: {accessibleLocation}";
                            Log("SendMail", $"Linked attachment: {accessibleLocation}");
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "SendMail: Failed to copy attachment to share");
                            body += Environment.NewLine + $"Failed to copy attachment: {att} - {ex.Message}";
                        }
                    }
                    else
                    {
                        // No LargeFilesShare configured - attach directly
                        message.Attachments.Add(new Attachment(att));
                        attached.Add(new FileInfo(att));
                        Log("SendMail", $"Attached: {att}");
                    }
                }
            }

            // ?? Embed files ? inline content into body ?????????????????
            if (missingNote is not null)
                body += Environment.NewLine + missingNote;

            if (!string.IsNullOrWhiteSpace(resolved.Embed))
            {
                var embeddedBody = "";

                foreach (var em in MailDiagnostics.SplitPaths(resolved.Embed))
                {
                    if (!File.Exists(em))
                    {
                        _logger.LogWarning("SendMail: File to be embedded not found: {Path}", em);
                        Log("SendMail", $"\u26A0 Embed file not found: {em} - using Body");
                        continue;
                    }

                    var fileInfo = new FileInfo(em);

                    // Files over 500 KB ? redirect to LargeFilesShare as link
                    if (fileInfo.Length > 524_288 && !string.IsNullOrWhiteSpace(resolved.LargeFilesShare))
                    {
                        var accessibleLocation = Path.Combine(resolved.LargeFilesShare, Path.GetFileName(em));
                        try
                        {
                            File.Copy(em, accessibleLocation, overwrite: true);
                            embeddedBody += Environment.NewLine + $"Link {linkCount++}: {accessibleLocation}";
                            Log("SendMail", $"Large embed redirected to link: {accessibleLocation}");
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "SendMail: Failed to copy embed to share");
                            embeddedBody += Environment.NewLine + $"Failed to copy embed: {em} - {ex.Message}";
                        }
                        continue;
                    }

                    embeddedBody += Environment.NewLine + File.ReadAllText(em);
                    Log("SendMail", $"Embedded: {em} ({fileInfo.Length:N0} bytes)");
                }

                // Merge embedded content into the body as HTML
                if (!string.IsNullOrWhiteSpace(embeddedBody))
                {
                    isHtml = true;
                    var wrappedBody = $"<br /><div style='white-space:pre-wrap'>{body}</div>";

                    // If the embedded file is HTML with a </body> tag, inject before it
                    if (embeddedBody.Contains("</body>", StringComparison.OrdinalIgnoreCase))
                    {
                        body = embeddedBody
                            .Replace("</Body>", $"{wrappedBody}</Body>")
                            .Replace("</body>", $"{wrappedBody}</body>");
                    }
                    else
                    {
                        // Plain embedded content - wrap everything in HTML
                        body = $"<html><body>{embeddedBody}<br /><div style='white-space:pre-wrap'>{body}</div></body></html>";
                    }

                    message.AlternateViews.Add(
                        AlternateView.CreateAlternateViewFromString(body, null, MediaTypeNames.Text.Html));
                }
            }

            // The reader's first question about a failed run, answered before the report itself.
            var runSession = string.IsNullOrEmpty(ctx.SessionId) ? null : _sessionManager.GetSession(ctx.SessionId);
            message.Subject = Core.Timeline.RunFailureMail.PrefixSubject(
                message.Subject, Core.Timeline.RunFailureMail.SubjectPrefix(runSession, DateTime.UtcNow));
            var withSummary = Core.Timeline.RunFailureMail.Prepend(body, isHtml, runSession, DateTime.UtcNow);
            if (!ReferenceEquals(withSummary, body))
            {
                body = withSummary;
                if (message.AlternateViews.Count > 0)
                {
                    message.AlternateViews.Clear();
                    message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(body, null, MediaTypeNames.Text.Html));
                }
                Log("SendMail", "Added the failure summary to the top of the mail");
            }

            // ?? Finalize body ??????????????????????????????????????????
            message.IsBodyHtml = isHtml;
            message.Body = body;

            // ?? Send ???????????????????????????????????????????????????
            var messageId = MailDiagnostics.StampMessageId(message);
            smtpClient.Send(message);

            var sent = MailDiagnostics.DescribeSent(messageId, _config.SmtpServer, _config.SmtpPort, message);
            Log("SendMail", $"\u2713 {sent}");
            _logger.LogInformation("SendMail {Sent}", sent);

            return new ActionResult(true, 0, "") { Warning = missingNote };
        }
        catch (Exception ex)
        {
            var reason = MailDiagnostics.DescribeFailure(ex, _config.SmtpServer, _config.SmtpPort, attached);
            _logger.LogError(ex, "SendMail failed: From={From}, To={To}", resolved.From, resolved.To);
            Log("SendMail", $"\u2717 {reason}");
            return new ActionResult(false, -1, reason);
        }
    }
}

using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TestController.Api.Interceptors;
using TestController.Api.Security;
using TestControllerGrpc.Authorization;
using TestControllerGrpc.Configuration;
using TestControllerGrpc.Core.PipelineAssistant;
using TestControllerGrpc.Features;
using TestControllerGrpc.Identity;
using TestControllerGrpc.Services;

namespace TestController.Api.Controllers;

/// <summary>
/// Pipeline Assistant over REST. Served by the controller app, which owns the WatchList and the Parameters folder;
/// the standalone WebApi forwards here. Apply takes only a proposal id: the server re-runs the proposal it stored.
/// </summary>
[ApiController]
[Route("api/pipeline-assistant")]
[Authorize(Policy = SecurityPolicies.User)]
[RequireFeature(FeatureKeys.PipelineAssistant)]
[RequirePermission(Permission.Pipeline_Author)]
public partial class PipelineAssistantController : ControllerBase
{
    private const int MaxRequestLength = 500;
    private const int MaxAnswers = 10;
    private const int MaxAnswerLength = 100;

    [GeneratedRegex(@"^[a-z_]{1,32}$")]
    private static partial Regex AnswerKey();

    [GeneratedRegex(@"^[0-9a-f]{32}$")]
    private static partial Regex ProposalId();

    public sealed record ProposeBody(string? Request, Dictionary<string, string>? Answers);

    public sealed record ApplyBody(string? ProposalId);

    /// <summary>POST /api/pipeline-assistant/propose — questions, or pipelines with the problems Validate All found.</summary>
    [HttpPost("propose")]
    public IActionResult Propose([FromBody] ProposeBody? body)
    {
        if (Service() is not { } service) return NotHosted();
        if (body?.Request is not { } text || !IsText(text, MaxRequestLength)
            || body.Answers is { } a && (a.Count > MaxAnswers || a.Any(x => !AnswerKey().IsMatch(x.Key) || !IsText(x.Value, MaxAnswerLength))))
            return BadRequest(ApiErrorFactory.BadRequest(
                $"Body must be {{ \"request\": \"...\" (1-{MaxRequestLength} characters), \"answers\": {{ \"slot\": \"value\" }} }} with at most {MaxAnswers} answers."));

        var (id, result) = service.Propose(text.Trim(), body.Answers);
        return Ok(new
        {
            proposalId = id,
            request = result.Request,
            questions = result.Questions.Select(q => new { id = q.Id, text = Clean(q.Text), chips = q.Chips }),
            confirmations = result.Confirmations.Select(Clean),
            notes = result.Notes.Select(Clean),
            pipelines = result.Pipelines.Select(p => new { tag = p.Tag, summary = Clean(p.Summary), xml = p.Xml }),
            problems = result.Problems.Select(p => new { level = p.Level, rule = p.Rule, pipeline = p.Pipeline, text = Clean(p.Text), fix = service.FixFor(p.Rule) }),
            canApply = id is not null && result.Problems.All(p => p.Level != "FAIL"),
            canUndo = service.LastChange is not null,
        });
    }

    /// <summary>POST /api/pipeline-assistant/apply — adds the proposed pipelines and their parameter entries as one change set.</summary>
    [HttpPost("apply")]
    public async Task<IActionResult> Apply([FromBody] ApplyBody? body, CancellationToken ct)
    {
        if (Service() is not { } service) return NotHosted();
        if (body?.ProposalId is not { } id || !ProposalId().IsMatch(id))
            return BadRequest(ApiErrorFactory.BadRequest("Body must be { \"proposalId\": \"<id from propose>\" }."));
        if (await Caller(ct) is not { } caller) return WriteForbidden();

        return Result(await service.ApplyAsync(id, caller, ct), service);
    }

    /// <summary>POST /api/pipeline-assistant/undo — restores the backups of the last change set if nothing changed since.</summary>
    [HttpPost("undo")]
    public async Task<IActionResult> Undo(CancellationToken ct)
    {
        if (Service() is not { } service) return NotHosted();
        if (await Caller(ct) is not { } caller) return WriteForbidden();

        return Result(await service.UndoAsync(caller, ct), service);
    }

    public sealed record ForgetBody(string? Phrase, string? Slot);

    /// <summary>GET /api/pipeline-assistant/admin — learned words with their evidence, and the metrics.</summary>
    [HttpGet("admin")]
    public IActionResult Admin()
    {
        if (Service() is not { } service) return NotHosted();
        var (words, m) = service.Admin();
        return Ok(new
        {
            promoteAfter = service.Kb.Defaults.Learning.PromoteAfter,
            words = words.Select(w => new { phrase = w.Phrase, slot = w.Slot, status = w.Status.ToString(), value = w.Value, evidence = w.Evidence }),
            metrics = new
            {
                requests = m.Requests,
                accepts = m.Accepts,
                pipelinesAdded = m.PipelinesAdded,
                questionsPerPipeline = m.QuestionsPerPipeline,
                editsAfterProposal = m.EditsAfterProposal,
                firstRunPassRate = m.FirstRunPassRate,
                firstRunsKnown = m.FirstRunsKnown,
                medianRequestToAcceptedSeconds = m.MedianRequestToAccepted?.TotalSeconds,
            },
        });
    }

    /// <summary>POST /api/pipeline-assistant/admin/forget — Revert one learned word.</summary>
    [HttpPost("admin/forget")]
    public async Task<IActionResult> Forget([FromBody] ForgetBody? body, CancellationToken ct)
    {
        if (Service() is not { } service) return NotHosted();
        if (body?.Phrase is not { } phrase || !IsText(phrase, MaxAnswerLength) || body.Slot is not { } slot || !AnswerKey().IsMatch(slot))
            return BadRequest(ApiErrorFactory.BadRequest("Body must be { \"phrase\": \"...\", \"slot\": \"pool\" }."));
        if (await Caller(ct) is not { } caller) return WriteForbidden();

        var outcome = await service.ForgetAsync(phrase, slot, caller, ct);
        var result = new { status = outcome.Status.ToString(), message = Clean(outcome.Message) };
        return outcome.Status switch
        {
            AssistantActionStatus.Undone => Ok(result),
            AssistantActionStatus.Denied => StatusCode(StatusCodes.Status403Forbidden, result),
            _ => NotFound(result),
        };
    }

    private IActionResult Result(AssistantActionOutcome outcome, PipelineAssistantService service)
    {
        var body = new
        {
            status = outcome.Status.ToString(),
            message = Clean(outcome.Message),
            tags = outcome.Tags,
            canUndo = service.LastChange is not null,
        };
        return outcome.Status switch
        {
            AssistantActionStatus.Applied or AssistantActionStatus.NothingNew or AssistantActionStatus.Undone => Ok(body),
            AssistantActionStatus.Blocked => UnprocessableEntity(body),
            AssistantActionStatus.Expired => NotFound(body),
            AssistantActionStatus.Denied => StatusCode(StatusCodes.Status403Forbidden, body),
            AssistantActionStatus.Failed => StatusCode(StatusCodes.Status500InternalServerError, body),
            _ => Conflict(body),
        };
    }

    /// <summary>
    /// The writing caller. RequirePermission fails open in Default mode, where the web client is read-only by design,
    /// so only the controller app may write then (same rule as Pipeline Builder Create).
    /// </summary>
    private async Task<IUserContext?> Caller(CancellationToken ct)
    {
        var isWpf = string.Equals(Request.Headers["X-Source"].FirstOrDefault(), "WPF", StringComparison.OrdinalIgnoreCase);
        var rbacOn = HttpContext.RequestServices.GetService<IOptionsMonitor<RbacOptions>>()?.CurrentValue.Enabled == true;
        if (!rbacOn && !isWpf) return null;

        var kind = isWpf ? ClientKind.Wpf : ClientKind.Web;
        var user = HttpContext.RequestServices.GetService<SessionAuthInterceptor>() is { } interceptor
            ? await interceptor.ResolveUserAsync(Request.Headers.Authorization.FirstOrDefault(), kind, ct)
            : null;
        return user ?? (rbacOn ? null : DefaultUser.ForClient(kind));
    }

    private ObjectResult WriteForbidden() => StatusCode(StatusCodes.Status403Forbidden, ApiErrorFactory.Forbidden(
        "Pipelines can only be added by an Administrator in Secured mode, or from the controller app."));

    private PipelineAssistantService? Service() => HttpContext.RequestServices.GetService<PipelineAssistantService>();

    private NotFoundObjectResult NotHosted() => NotFound(ApiErrorFactory.NotFound(
        "The Pipeline Assistant is served by the controller app. This host has no WatchList or Parameters folder to add to."));

    private static bool IsText(string? value, int max) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl);

    private static string Clean(string text) => SecurityRedactor.Redact(text) ?? text;
}

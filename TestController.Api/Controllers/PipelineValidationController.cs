using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using TestController.Api.Security;
using TestControllerGrpc.Authorization;
using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Services;

namespace TestController.Api.Controllers;

/// <summary>Validate All Pipelines over REST, served by the host that runs the pipelines (see PreflightController).</summary>
[ApiController]
[Route("api/pipelines/validate")]
[Authorize(Policy = SecurityPolicies.User)]
public class PipelineValidationController : ControllerBase
{
    private readonly IVocabularyMonitor _vocabMonitor;
    private readonly IAppLogger _logger;

    public PipelineValidationController(IVocabularyMonitor vocabMonitor, IAppLogger logger)
    {
        _vocabMonitor = vocabMonitor;
        _logger = logger;
    }

    /// <summary>GET /api/pipelines/validate?mode=quick|full — every pipeline's readiness; never runs anything.</summary>
    [HttpGet]
    [RequirePermission(Permission.Pipeline_View)]
    public async Task<IActionResult> Validate([FromQuery] string? mode, CancellationToken ct)
    {
        if (!PipelineValidationApi.TryParseMode(mode, out var parsed))
            return Problem("mode must be 'quick' or 'full'.", statusCode: StatusCodes.Status400BadRequest);

        if (parsed == ValidationMode.Full
            && !await RbacGate.IsAuthorizedAsync(HttpContext, Permission.Pipeline_Trigger, resourceId: null, ct))
            return new ObjectResult(PipelineValidationApi.FullModeDenied()) { StatusCode = StatusCodes.Status403Forbidden };

        var config = _vocabMonitor.CurrentConfig;
        if (config is null) return Problem("WatchList is not loaded.", statusCode: StatusCodes.Status503ServiceUnavailable);

        ValidateAllResult result;
        try
        {
            var live = HttpContext.RequestServices.GetService<PreflightService>();
            result = new PipelineValidator(live).ValidateAll(config, parsed);
        }
        catch (Exception ex)
        {
            _logger.Error("ValidateAll", "Validate All failed to run", ex);
            return Problem($"Validate All failed to run: {ex.Message}", statusCode: StatusCodes.Status500InternalServerError);
        }

        _logger.Info("ValidateAll", $"{result.Mode}: {result.Summary}");
        return Ok(PipelineValidationApi.ToResponse(result));
    }
}

/// <summary>Mode parsing, the Full-mode denial and the wire shape, shared with the web tier's proxy endpoint.</summary>
public static class PipelineValidationApi
{
    public static bool TryParseMode(string? mode, out ValidationMode parsed)
    {
        parsed = ValidationMode.Quick;
        if (string.IsNullOrWhiteSpace(mode) || string.Equals(mode, "quick", StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.Equals(mode, "full", StringComparison.OrdinalIgnoreCase)) return false;
        parsed = ValidationMode.Full;
        return true;
    }

    public static ProblemDetails FullModeDenied()
    {
        var problem = ApiErrorFactory.Forbidden(
            "Full mode probes paths, shares and agents, so it needs the Pipeline_Trigger permission. Quick mode is available.");
        problem.Extensions["code"] = "PERMISSION_DENIED";
        problem.Extensions["requiredPermission"] = nameof(Permission.Pipeline_Trigger);
        return problem;
    }

    /// <summary>Token values arrive masked from the validator; every free-text field is redacted again on the way out.</summary>
    public static object ToResponse(ValidateAllResult result) => new
    {
        mode = result.Mode.ToString(),
        summary = result.Summary,
        exitCode = result.ExitCode,
        elapsedSeconds = result.Elapsed.TotalSeconds,
        startedUtc = result.StartedUtc,
        notes = result.Notes.Select(Clean),
        counts = new
        {
            ok = result.Count(PipelineReadiness.Ok),
            warn = result.Count(PipelineReadiness.Warn),
            fail = result.Count(PipelineReadiness.Fail),
        },
        pipelines = result.Pipelines.Select(p => new
        {
            tag = p.Tag,
            status = p.Status.ToString(),
            parameterSource = p.ParameterSource,
            buildNote = Clean(p.BuildNote),
            problemSummary = Clean(p.ProblemSummary),
            problems = p.Problems.Select(x => new
            {
                severity = x.Severity.ToString(),
                message = Clean(x.Message),
                steps = x.Steps,
                fixHint = x.FixHint is null ? null : Clean(x.FixHint),
                token = x.Token,
            }),
            tokens = p.Tokens.Select(t => new
            {
                token = t.Token,
                value = Clean(t.Value),
                sourceLayer = t.SourceLayer,
                usedBy = t.UsedBy,
            }),
        }),
        text = result.ToPlainText(),
        markdown = result.ToMarkdown(),
    };

    private static string Clean(string text) => SecurityRedactor.Redact(text) ?? text;
}

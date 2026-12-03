using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using TestController.Api.Security;
using TestControllerGrpc.Authorization;
using TestControllerGrpc.Core.Timeline;

namespace TestController.Api.Controllers;

/// <summary>Run timeline over REST, served by the host that runs the pipelines; the standalone web tier proxies here.</summary>
[ApiController]
[Route("api/execution")]
[Authorize(Policy = SecurityPolicies.User)]
public class TimelineController(RunTimelineService timeline) : ControllerBase
{
    /// <summary>GET /api/execution/timeline/runs — the run picker: last 20, running first.</summary>
    [HttpGet("timeline/runs")]
    [RequirePermission(Permission.Pipeline_View)]
    public IActionResult Runs() => Ok(timeline.ListRuns());

    /// <summary>GET /api/execution/sessions/{sessionId}/timeline — one run's timeline model.</summary>
    [HttpGet("sessions/{sessionId}/timeline")]
    [RequirePermission(Permission.Pipeline_View)]
    public async Task<IActionResult> Get(string sessionId, CancellationToken ct)
    {
        if (!TimelineApi.IsValidSessionId(sessionId))
            return Problem("sessionId must be 1-64 letters, digits, '-' or '_'.", statusCode: StatusCodes.Status400BadRequest);

        var model = await timeline.GetAsync(sessionId, otherAgents: null, ct);
        return model is null
            ? Problem($"Run '{sessionId}' not found.", statusCode: StatusCodes.Status404NotFound)
            : Ok(model);
    }

    /// <summary>GET /api/execution/sessions/{sessionId}/failure-analysis — root causes, consequences and verdict.</summary>
    [HttpGet("sessions/{sessionId}/failure-analysis")]
    [RequirePermission(Permission.Pipeline_View)]
    public async Task<IActionResult> FailureAnalysis(string sessionId, CancellationToken ct)
    {
        if (!TimelineApi.IsValidSessionId(sessionId))
            return Problem("sessionId must be 1-64 letters, digits, '-' or '_'.", statusCode: StatusCodes.Status400BadRequest);

        var report = await timeline.GetFailureReportAsync(sessionId, ct);
        return report is null
            ? Problem($"Run '{sessionId}' not found.", statusCode: StatusCodes.Status404NotFound)
            : Ok(report);
    }
}

public static partial class TimelineApi
{
    public static bool IsValidSessionId(string? sessionId) => sessionId is not null && SessionIdPattern().IsMatch(sessionId);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex SessionIdPattern();
}

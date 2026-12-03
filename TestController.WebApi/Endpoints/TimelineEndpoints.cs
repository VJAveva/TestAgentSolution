using TestController.Api.Controllers;
using TestController.Api.Security;
using TestController.WebApi.Services;
using TestControllerGrpc.Authorization;
using TestControllerGrpc.Core.Timeline;

namespace TestController.WebApi.Endpoints;

/// <summary>
/// Run timeline for the web client. Co-located, the controller answers (it runs the pipelines and keeps the duration
/// history); standalone, this host answers for its own runs with every estimate "unavailable".
/// </summary>
public static class TimelineEndpoints
{
    public static RouteGroupBuilder MapTimelineEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/timeline/runs", Runs).RequirePermission(Permission.Pipeline_View);
        group.MapGet("/sessions/{sessionId}/timeline", Get).RequirePermission(Permission.Pipeline_View);
        group.MapGet("/sessions/{sessionId}/failure-analysis", FailureAnalysis).RequirePermission(Permission.Pipeline_View);
        return group;
    }

    private static async Task<IResult> FailureAnalysis(
        string sessionId, ControllerProxyService proxy, HttpContext httpContext, RunTimelineService timeline, CancellationToken ct)
    {
        if (!TimelineApi.IsValidSessionId(sessionId))
            return Results.Problem("sessionId must be 1-64 letters, digits, '-' or '_'.", statusCode: StatusCodes.Status400BadRequest);

        if (proxy.IsConfigured)
            return await Forward(proxy, httpContext, $"/api/execution/sessions/{sessionId}/failure-analysis");

        var report = await timeline.GetFailureReportAsync(sessionId, ct);
        return report is null
            ? Results.Problem($"Run '{sessionId}' not found.", statusCode: StatusCodes.Status404NotFound)
            : Results.Ok(report);
    }

    private static async Task<IResult> Runs(ControllerProxyService proxy, HttpContext httpContext, RunTimelineService timeline)
        => proxy.IsConfigured
            ? await Forward(proxy, httpContext, "/api/execution/timeline/runs")
            : Results.Ok(timeline.ListRuns());

    private static async Task<IResult> Get(
        string sessionId, ControllerProxyService proxy, HttpContext httpContext, RunTimelineService timeline, CancellationToken ct)
    {
        if (!TimelineApi.IsValidSessionId(sessionId))
            return Results.Problem("sessionId must be 1-64 letters, digits, '-' or '_'.", statusCode: StatusCodes.Status400BadRequest);

        if (proxy.IsConfigured)
            return await Forward(proxy, httpContext, $"/api/execution/sessions/{sessionId}/timeline");

        var model = await timeline.GetAsync(sessionId, otherAgents: null, ct);
        return model is null
            ? Results.Problem($"Run '{sessionId}' not found.", statusCode: StatusCodes.Status404NotFound)
            : Results.Ok(model);
    }

    private static async Task<IResult> Forward(ControllerProxyService proxy, HttpContext httpContext, string path)
    {
        var response = await proxy.ForwardGetAsync(path, httpContext.Request.Headers.Authorization.FirstOrDefault());
        if (response is null)
            return Results.Problem(
                "The timeline comes from the controller, which is not reachable. Start the controller and retry.",
                statusCode: StatusCodes.Status502BadGateway);

        using (response)
        {
            var content = await response.Content.ReadAsStringAsync();
            return Results.Content(content, "application/json", statusCode: (int)response.StatusCode);
        }
    }
}

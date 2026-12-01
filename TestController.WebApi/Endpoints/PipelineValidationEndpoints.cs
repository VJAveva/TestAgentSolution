using TestController.Api.Controllers;
using TestController.Api.Security;
using TestController.WebApi.Services;
using TestControllerGrpc.Authorization;
using TestControllerGrpc.Core.Preflight;
using TestControllerGrpc.Models;
using TestControllerGrpc.Services;

namespace TestController.WebApi.Endpoints;

/// <summary>
/// GET /api/pipelines/validate for the web client. Co-located, the controller answers (same identity and
/// WatchList as the WPF window); standalone, this host validates its own WatchList, Quick checks only.
/// </summary>
public static class PipelineValidationEndpoints
{
    public static RouteGroupBuilder MapPipelineValidationEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/validate", Validate).RequirePermission(Permission.Pipeline_View);
        return group;
    }

    private static async Task<IResult> Validate(
        string? mode,
        ControllerProxyService proxy,
        HttpContext httpContext,
        WatchListFileService fileService,
        IAppLogger logger)
    {
        if (!PipelineValidationApi.TryParseMode(mode, out var parsed))
            return Results.Problem("mode must be 'quick' or 'full'.", statusCode: StatusCodes.Status400BadRequest);

        if (parsed == ValidationMode.Full && !await PermissionGuard.IsAllowedAsync(httpContext, Permission.Pipeline_Trigger))
            return Results.Problem(PipelineValidationApi.FullModeDenied());

        if (proxy.IsConfigured)
        {
            var response = await proxy.ForwardGetAsync(
                $"/api/pipelines/validate?mode={(parsed == ValidationMode.Full ? "full" : "quick")}",
                httpContext.Request.Headers.Authorization.FirstOrDefault());

            if (response is null)
            {
                // A local answer would read a different WatchList under a different identity; say so instead.
                logger.Warn("ValidateAll", "Controller unreachable; cannot validate pipelines from the web tier.");
                return Results.Problem(
                    "Validate All runs on the controller, which is not reachable. Start the controller and retry.",
                    statusCode: StatusCodes.Status502BadGateway);
            }

            using (response)
            {
                var content = await response.Content.ReadAsStringAsync();
                return Results.Content(content, "application/json", statusCode: (int)response.StatusCode);
            }
        }

        WatchListConfig config;
        try
        {
            config = fileService.Load();
        }
        catch (Exception ex)
        {
            return Results.Problem($"Failed to load WatchList: {ex.Message}", statusCode: StatusCodes.Status500InternalServerError);
        }

        ValidateAllResult result;
        try
        {
            result = new PipelineValidator().ValidateAll(config, parsed);
        }
        catch (Exception ex)
        {
            logger.Error("ValidateAll", "Validate All failed to run", ex);
            return Results.Problem($"Validate All failed to run: {ex.Message}", statusCode: StatusCodes.Status500InternalServerError);
        }

        logger.Info("ValidateAll", $"{result.Mode}: {result.Summary}");
        return Results.Ok(PipelineValidationApi.ToResponse(result));
    }
}

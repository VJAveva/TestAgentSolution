using TestControllerGrpc.Services;

namespace TestController.WebApi.Services;

/// <summary>
/// Sends <c>/api/maintenance/*</c> to the WPF controller, which runs the maintenance engine and holds the update
/// reports; this host has neither and would answer 503. The controller re-checks the caller's bearer token.
/// </summary>
public sealed class MaintenanceForwardingMiddleware
{
    internal const string Prefix = "/api/maintenance";

    internal const string UnreachableJson =
        "{\"error\":\"controller-unreachable\",\"detail\":\"Fleet maintenance runs on the controller, which is not reachable. Nothing was started; start the controller and retry.\"}";

    private readonly RequestDelegate _next;

    public MaintenanceForwardingMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context, ControllerProxyService proxy, IAppLogger logger)
    {
        if (!proxy.IsConfigured || !ShouldForward(context.Request))
        {
            await _next(context);
            return;
        }

        var pathAndQuery = context.Request.Path + context.Request.QueryString;
        var authHeader = context.Request.Headers.Authorization.FirstOrDefault();

        HttpResponseMessage? response;
        if (HttpMethods.IsGet(context.Request.Method))
        {
            response = await proxy.ForwardGetAsync(pathAndQuery, authHeader);
        }
        else
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync(context.RequestAborted);
            response = await proxy.ForwardWithBodyAsync(new HttpMethod(context.Request.Method), pathAndQuery, authHeader,
                body.Length == 0 ? null : body, context.Request.ContentType ?? "application/json");
        }

        using (response)
        {
            if (response is null)
            {
                logger.Warn("MaintenanceForward", $"Controller unreachable forwarding {context.Request.Method} {pathAndQuery}.");
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(UnreachableJson);
                return;
            }

            context.Response.StatusCode = (int)response.StatusCode;
            if (response.Content.Headers.ContentType?.ToString() is { Length: > 0 } contentType)
                context.Response.ContentType = contentType;

            var payload = await response.Content.ReadAsByteArrayAsync();
            if (payload.Length > 0)
                await context.Response.Body.WriteAsync(payload);
        }
    }

    internal static bool ShouldForward(HttpRequest request)
    {
        var path = request.Path.Value ?? "";
        return path.Equals(Prefix, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(Prefix + "/", StringComparison.OrdinalIgnoreCase);
    }
}

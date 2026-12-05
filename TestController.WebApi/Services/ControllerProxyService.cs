using System.Net.Http.Json;
using System.Text.Json;

namespace TestController.WebApi.Services;

/// <summary>
/// Proxies dashboard requests to the WPF controller's embedded API when the
/// standalone WebApi is running alongside the WPF controller on the same
/// machine. This bridges the gap where executions triggered from the WPF app
/// are invisible to the standalone WebApi's own ExecutionSessionManager.
///
/// Configure via appsettings: <c>"ControllerProxyUrl": "http://localhost:5200"</c>
/// </summary>
public sealed class ControllerProxyService : IDisposable
{
    private readonly HttpClient _http;
    private readonly ILogger<ControllerProxyService> _logger;
    private readonly string? _baseUrl;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public ControllerProxyService(IConfiguration config, ILogger<ControllerProxyService> logger)
    {
        _logger = logger;
        _baseUrl = config["ControllerProxyUrl"];

        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    }

    internal ControllerProxyService(string baseUrl, HttpMessageHandler handler, ILogger<ControllerProxyService> logger)
    {
        _logger = logger;
        _baseUrl = baseUrl;
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
    }

    /// <summary>Whether a WPF controller proxy URL is configured.</summary>
    public bool IsConfigured => !string.IsNullOrEmpty(_baseUrl);

    /// <summary>The configured WPF controller base URL (e.g. <c>http://localhost:5200</c>), or null.</summary>
    public string? BaseUrl => _baseUrl;

    /// <summary>
    /// Fetches dashboard session data from the WPF controller's embedded API.
    /// Returns null on any failure (timeout, unreachable, bad response) so the
    /// caller can fall back to local data gracefully.
    /// </summary>
    public async Task<DashboardSessionsResponse?> GetDashboardSessionsAsync()
    {
        if (!IsConfigured) return null;

        try
        {
            var response = await _http.GetAsync($"{_baseUrl}/api/execution/dashboard-sessions");
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Controller proxy returned {Status}", response.StatusCode);
                return null;
            }

            return await response.Content.ReadFromJsonAsync<DashboardSessionsResponse>(JsonOptions);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogDebug("Controller proxy unavailable: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Fetches execution status from the WPF controller.
    /// </summary>
    public async Task<ExecutionStatusResponse?> GetExecutionStatusAsync()
    {
        if (!IsConfigured) return null;

        try
        {
            return await _http.GetFromJsonAsync<ExecutionStatusResponse>(
                $"{_baseUrl}/api/execution/status", JsonOptions);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogDebug("Controller proxy status unavailable: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Fetches active sessions list from the WPF controller.
    /// </summary>
    public async Task<SessionsListResponse?> GetSessionsAsync()
    {
        if (!IsConfigured) return null;

        try
        {
            return await _http.GetFromJsonAsync<SessionsListResponse>(
                $"{_baseUrl}/api/execution/sessions", JsonOptions);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogDebug("Controller proxy sessions unavailable: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Fetches recent log entries for a specific session from the WPF controller.
    /// </summary>
    public async Task<JsonElement?> GetRecentLogsAsync(string sessionId, int count = 200)
    {
        if (!IsConfigured) return null;

        try
        {
            var response = await _http.GetAsync(
                $"{_baseUrl}/api/execution/{Uri.EscapeDataString(sessionId)}/recent-logs?count={count}");
            if (!response.IsSuccessStatusCode) return null;

            var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            return doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogDebug("Controller proxy logs unavailable: {Message}", ex.Message);
            return null;
        }
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// Forwards a GET request to the WPF controller with the caller's Authorization header.
    /// Phase 3a: used by lock proxy endpoints.
    /// </summary>
    public async Task<HttpResponseMessage?> ForwardGetAsync(string path, string? authorizationHeader)
    {
        if (!IsConfigured) return null;

        try
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}{path}");
            if (!string.IsNullOrWhiteSpace(authorizationHeader))
                request.Headers.TryAddWithoutValidation("Authorization", authorizationHeader);

            return await _http.SendAsync(request);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug("Controller proxy forward GET unavailable: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Forwards a DELETE request to the WPF controller with the caller's Authorization header.
    /// Phase 3a: used by lock proxy endpoints.
    /// </summary>
    public async Task<HttpResponseMessage?> ForwardDeleteAsync(string path, string? authorizationHeader)
    {
        if (!IsConfigured) return null;

        try
        {
            var request = new HttpRequestMessage(HttpMethod.Delete, $"{_baseUrl}{path}");
            if (!string.IsNullOrWhiteSpace(authorizationHeader))
                request.Headers.TryAddWithoutValidation("Authorization", authorizationHeader);

            return await _http.SendAsync(request);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug("Controller proxy forward DELETE unavailable: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Forwards a POST request to the WPF controller with the caller's Authorization header.
    /// Phase 2a: ensures the controller-side authz sees the original user, not the proxy's identity.
    /// </summary>
    public async Task<HttpResponseMessage?> ForwardPostAsync(string path, string? authorizationHeader)
    {
        if (!IsConfigured) return null;

        try
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}{path}");
            if (!string.IsNullOrWhiteSpace(authorizationHeader))
                request.Headers.TryAddWithoutValidation("Authorization", authorizationHeader);

            return await _http.SendAsync(request);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug("Controller proxy forward unavailable: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Forwards a request (optionally with a JSON body) to the WPF controller, preserving the
    /// caller's Authorization header. Used by auth proxy endpoints on the secondary host.
    /// </summary>
    public async Task<HttpResponseMessage?> ForwardWithBodyAsync(
        HttpMethod method, string path, string? authorizationHeader, string? jsonBody, string contentType)
    {
        if (!IsConfigured) return null;

        try
        {
            var request = new HttpRequestMessage(method, $"{_baseUrl}{path}");
            if (!string.IsNullOrWhiteSpace(authorizationHeader))
                request.Headers.TryAddWithoutValidation("Authorization", authorizationHeader);

            if (jsonBody is not null)
                request.Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, contentType);

            return await _http.SendAsync(request);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogDebug("Controller proxy forward-with-body unavailable: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Forwards an execution-write request (trigger/cancel/retry) to the WPF controller so the
    /// pipeline runs on the controller node — local commands, rCloud revert and email execute
    /// under the controller identity. Carries the caller's identity (Authorization + X-User-Id +
    /// X-Source) so the controller's pipeline-lock owner and audit reflect the web user, while OS
    /// execution runs under the controller's interactive identity.
    /// Returns null when unreachable so the caller can surface a clear "controller-unreachable" error.
    /// </summary>
    public async Task<HttpResponseMessage?> ForwardExecutionAsync(
        HttpMethod method, string pathAndQuery, string? authorizationHeader,
        string? userId, string? source, string? body, string contentType)
    {
        if (!IsConfigured) return null;

        try
        {
            var request = new HttpRequestMessage(method, $"{_baseUrl}{pathAndQuery}");
            if (!string.IsNullOrWhiteSpace(authorizationHeader))
                request.Headers.TryAddWithoutValidation("Authorization", authorizationHeader);
            if (!string.IsNullOrWhiteSpace(userId))
                request.Headers.TryAddWithoutValidation("X-User-Id", userId);
            request.Headers.TryAddWithoutValidation(
                "X-Source", string.IsNullOrWhiteSpace(source) ? "WebClient" : source);

            if (!string.IsNullOrEmpty(body))
            {
                // The incoming Content-Type may carry parameters (e.g. "application/json; charset=utf-8").
                // StringContent's mediaType ctor arg accepts only a bare media type and throws
                // FormatException on parameters, so set the header via MediaTypeHeaderValue.Parse,
                // which accepts the full value. Fall back to application/json when absent/invalid.
                var content = new StringContent(body, System.Text.Encoding.UTF8);
                try
                {
                    if (!string.IsNullOrWhiteSpace(contentType))
                        content.Headers.ContentType =
                            System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
                }
                catch (FormatException)
                {
                    content.Headers.ContentType =
                        new System.Net.Http.Headers.MediaTypeHeaderValue("application/json")
                        {
                            CharSet = "utf-8",
                        };
                }
                request.Content = content;
            }

            return await _http.SendAsync(request);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning(
                "Controller proxy execution forward failed for {Path}: {Message}", pathAndQuery, ex.Message);
            return null;
        }
    }
}

// Response DTOs for deserialization
public record DashboardSessionsResponse
{
    public List<JsonElement> Active { get; init; } = [];
    public List<JsonElement> History { get; init; } = [];
}

public record ExecutionStatusResponse
{
    public bool IsExecuting { get; init; }
    public int ActiveCount { get; init; }
}

public record SessionsListResponse
{
    public int ActiveCount { get; init; }
    public bool HasActive { get; init; }
    public List<JsonElement> Sessions { get; init; } = [];
}

using NetRatel.Shared.Contracts.RemoteSupport;
using NetRatel.Web.Services.Authentication;
using Yarp.ReverseProxy.Model;

namespace NetRatel.Web.Configuration;

internal static class RemoteSupportViewerProxy
{
    internal const string BrowserRouteId = "remoteSupportV3BrowserRoute";
    internal const string ApiRouteId = "remoteSupportV3ViewerRoute";
    internal const string ControlBrowserRouteId = "remoteSupportV3ControlBrowserRoute";
    internal const string ControlApiRouteId = "remoteSupportV3ControlApiRoute";
    internal const string BrowserPrefix = "/remote-support/v3";
    private const string BrowserSessionPattern = BrowserPrefix + "/{tenantId:int}/{agentId:guid}/sessions/{sessionId:guid}";
    private const string ApiSessionPattern = "/api/v2/agents/{tenantId:int}/{agentId:guid}/remote-support/v3/sessions/{sessionId:guid}";
    private const string ApiSessionDestination = "/api/v2/agents/{tenantId}/{agentId}/remote-support/v3/sessions/{sessionId}";
    internal const string BrowserRoutePattern = BrowserSessionPattern + "/viewer";
    internal const string ApiRoutePattern = ApiSessionPattern + "/viewer";
    internal const string ApiDestination = ApiSessionDestination + "/viewer";
    internal const string ControlBrowserRoutePattern = BrowserSessionPattern + "/control";
    internal const string ControlApiRoutePattern = ApiSessionPattern + "/control";
    internal const string ControlApiDestination = ApiSessionDestination + "/control";

    public static string BrowserPath(int tenantId, Guid agentId, Guid sessionId) =>
        FormattableString.Invariant($"{BrowserPrefix}/{tenantId}/{agentId:D}/sessions/{sessionId:D}/viewer");

    public static string ControlPath(int tenantId, Guid agentId, Guid sessionId) =>
        FormattableString.Invariant($"{BrowserPrefix}/{tenantId}/{agentId:D}/sessions/{sessionId:D}/control");

    public static IApplicationBuilder UseRemoteSupportViewerScheme(this IApplicationBuilder app) =>
        app.Use((http, next) =>
        {
            // Some TLS ingress proxies report wss on upgrades. Use the scheme already
            // resolved by Forwarded Headers Middleware under the configured proxy trust.
            if (string.Equals(http.Request.Scheme, Uri.UriSchemeWss, StringComparison.OrdinalIgnoreCase) &&
                http.WebSockets.IsWebSocketRequest && IsViewerRoute(http))
                http.Request.IsHttps = true;

            return next(http);
        });

    public static IApplicationBuilder UseRemoteSupportViewerProxy(this IApplicationBuilder app, Uri? configuredOrigin)
    {
        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(RemoteSupportViewerProxy));
        return app.Use(async (http, next) =>
        {
            if (!IsViewerRoute(http))
            {
                await next();
                return;
            }

            http.Response.Headers.CacheControl = "no-store";
            var origin = RemoteSupportV3Protocol.ParseHttpsOrigin(http.Request.Headers.Origin.ToString());
            var publicOrigin = configuredOrigin ??
                RemoteSupportV3Protocol.ParseHttpsOrigin($"https://{http.Request.Host}");
            if (!http.Request.IsHttps)
            {
                Reject(http, logger, StatusCodes.Status403Forbidden, "viewer_https_required");
                return;
            }
            if (origin is null || !origin.Equals(publicOrigin))
            {
                Reject(http, logger, StatusCodes.Status403Forbidden, "viewer_origin_mismatch");
                return;
            }
            if (!http.WebSockets.IsWebSocketRequest)
            {
                Reject(http, logger, StatusCodes.Status426UpgradeRequired, "viewer_upgrade_required");
                return;
            }

            var provider = http.RequestServices.GetRequiredService<OperatorApiCredentialProvider>();
            var credential = await provider.GetCurrentCredentialAsync(http.RequestAborted);
            if (credential is null)
            {
                Reject(http, logger, StatusCodes.Status401Unauthorized, "viewer_operator_unauthorized");
                return;
            }

            var headers = http.Request.Headers;
            headers.Remove("Authorization");
            headers.Remove("Cookie");
            headers.Remove("X-NetRatel-Account-Request");
            if (credential.Kind == OperatorApiCredentialKind.LocalSessionCookie)
            {
                headers.Cookie = $"{credential.CookieName}={credential.Value}";
                headers["X-NetRatel-Account-Request"] = "1";
            }
            else
            {
                headers.Authorization = $"Bearer {credential.Value}";
            }
            await next();
            var expectedStatus = HttpMethods.IsConnect(http.Request.Method)
                ? StatusCodes.Status200OK : StatusCodes.Status101SwitchingProtocols;
            if (http.Response.StatusCode != expectedStatus)
                logger.LogWarning("Remote Support V3 viewer upgrade returned HTTP {StatusCode} at the Web proxy.",
                    http.Response.StatusCode);
        });
    }

    private static bool IsViewerRoute(HttpContext http) =>
        http.GetEndpoint()?.Metadata.GetMetadata<RouteModel>()?.Config.RouteId is BrowserRouteId or ApiRouteId or ControlBrowserRouteId or ControlApiRouteId;

    private static void Reject(HttpContext http, ILogger logger, int status, string reason)
    {
        http.Response.StatusCode = status;
        logger.LogDebug("Remote Support V3 viewer upgrade rejected at Web. Reason={ReasonCode}, status={StatusCode}.", reason, status);
    }
}

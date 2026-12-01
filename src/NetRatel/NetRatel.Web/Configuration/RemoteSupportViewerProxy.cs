using NetRatel.Shared.Contracts.RemoteSupport;
using NetRatel.Web.Services.Authentication;

namespace NetRatel.Web.Configuration;

internal static class RemoteSupportViewerProxy
{
    public static IApplicationBuilder UseRemoteSupportViewerProxy(this IApplicationBuilder app, Uri? configuredOrigin) =>
        app.Use(async (http, next) =>
        {
            if (!IsViewer(http.Request.Path))
            {
                await next();
                return;
            }

            var origin = RemoteSupportV3Protocol.ParseHttpsOrigin(http.Request.Headers.Origin.ToString());
            var publicOrigin = configuredOrigin ??
                RemoteSupportV3Protocol.ParseHttpsOrigin($"https://{http.Request.Host}");
            if (!http.Request.IsHttps || origin is null || !origin.Equals(publicOrigin))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var provider = http.RequestServices.GetRequiredService<OperatorApiCredentialProvider>();
            var credential = await provider.GetCurrentCredentialAsync(http.RequestAborted);
            if (credential is null)
            {
                http.Response.StatusCode = StatusCodes.Status401Unauthorized;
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
        });

    private static bool IsViewer(PathString path) =>
        path.StartsWithSegments("/api/v2/agents", StringComparison.OrdinalIgnoreCase) &&
        path.Value?.Contains("/remote-support/v3/sessions/", StringComparison.OrdinalIgnoreCase) == true &&
        path.Value.TrimEnd('/').EndsWith("/viewer", StringComparison.OrdinalIgnoreCase);
}

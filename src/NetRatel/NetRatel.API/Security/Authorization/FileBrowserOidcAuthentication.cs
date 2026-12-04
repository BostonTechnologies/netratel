using Microsoft.AspNetCore.Authentication.JwtBearer;
using NetRatel.ServiceDefaults;

namespace NetRatel.API.Security.Authorization;

internal static class FileBrowserOidcAuthentication
{
    private static readonly object SessionProofKey = new();

    public static Task ReadTokenAsync(MessageReceivedContext context)
    {
        const string bearer = "Bearer ";
        var authorization = context.Request.Headers.Authorization.ToString();
        if (!authorization.StartsWith(bearer, StringComparison.OrdinalIgnoreCase)) return Task.CompletedTask;
        var credential = authorization[bearer.Length..].Trim();
        if (!FileBrowserOidcCredential.IsWrapped(credential)) return Task.CompletedTask;

        if (!FileBrowserOidcCredential.IsFileApiPath(context.Request.Path.Value) ||
            !context.HttpContext.RequestServices.GetRequiredService<FileBrowserOidcCredential>().TryUnwrap(credential, out var token))
        {
            context.Fail("Invalid File Browser session credential.");
            return Task.CompletedTask;
        }

        // JwtBearer still validates the actual OIDC token. The file endpoints
        // require its authenticated identity as well as this session proof.
        context.Token = token;
        context.HttpContext.Items[SessionProofKey] = true;
        return Task.CompletedTask;
    }

    public static bool HasSessionProof(HttpContext http) => http.Items.ContainsKey(SessionProofKey);
}

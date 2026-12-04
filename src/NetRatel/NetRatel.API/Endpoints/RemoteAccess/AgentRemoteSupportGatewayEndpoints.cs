namespace NetRatel.API.Endpoints;

public static class AgentRemoteSupportGatewayEndpoints
{
    public static IEndpointRouteBuilder MapRetiredRemoteSupportV2Endpoints(this IEndpointRouteBuilder app)
    {
        app.MapMethods("/api/v2/agents/{tenantId:int}/{agentId:guid}/remote-support/v2/{**retiredPath}",
                ["GET", "POST", "CONNECT"], Retired)
            .RequireAuthorization("RemoteSupportOperator")
            .ExcludeFromDescription();
        return app;
    }

    private static IResult Retired(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        return Results.Problem(statusCode: StatusCodes.Status410Gone, title: "Remote Support V2 has been retired.",
            detail: "Upgrade to a Client that supports attended Remote Support and open the session from Fleet.",
            extensions: new Dictionary<string, object?> { ["code"] = "remote_support_upgrade_required" });
    }
}

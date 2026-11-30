using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using NetRatel.Infrastructure.Identity;
using NetRatel.Shared.Connectivity;

namespace NetRatel.API.Endpoints.Auth;

public static partial class IntegrationCredentialEndpoints
{
    private static void MapLifecycle(RouteGroupBuilder group)
    {
        group.MapGet("/expiry-options", ([FromServices] TimeProvider clock, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(IntegrationCredentialLifetime.Options(clock.GetUtcNow()));
        });

        group.MapPost("/{credentialId}/rotation", (string credentialId, IntegrationKeyRotationRequest request, ClaimsPrincipal principal,
            [FromServices] IntegrationCredentialLifecycle lifecycle, HttpContext context, CancellationToken ct) =>
            LifecycleAsync(principal, context, async owner => Results.Ok(await lifecycle.RotateAsync(owner, credentialId, request, ct))));
        group.MapPost("/{credentialId}/rotation/{requestId:guid}/acknowledge", (string credentialId, Guid requestId,
            IntegrationKeyRotationAcknowledgement request, ClaimsPrincipal principal, [FromServices] IntegrationCredentialLifecycle lifecycle,
            HttpContext context, CancellationToken ct) => LifecycleAsync(principal, context, async owner =>
            {
                await lifecycle.AcknowledgeRotationAsync(owner, credentialId, requestId, request.ExpectedRevision, ct);
                return Results.NoContent();
            }));

        group.MapPost("/{credentialId}/expiry/preview", (string credentialId, IntegrationExpiryPreviewRequest request, ClaimsPrincipal principal,
            [FromServices] IntegrationCredentialLifecycle lifecycle, HttpContext context, CancellationToken ct) =>
            LifecycleAsync(principal, context, async owner => Results.Ok(await lifecycle.PreviewExpiryAsync(owner, credentialId, request, ct))));
        group.MapPost("/{credentialId}/expiry/confirm", (string credentialId, IntegrationExpiryConfirmation request, ClaimsPrincipal principal,
            [FromServices] IntegrationCredentialLifecycle lifecycle, HttpContext context, CancellationToken ct) =>
            LifecycleAsync(principal, context, async owner => Results.Ok(await lifecycle.ExtendExpiryAsync(owner, credentialId, request.PlanToken, ct))));
    }

    private static async Task<IResult> LifecycleAsync(ClaimsPrincipal principal, HttpContext context, Func<string, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        var owner = PrincipalId(principal);
        if (owner is null || !IsCookieMutationValidated(principal, context)) return Results.Forbid();
        try { return await action(owner); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (UnauthorizedAccessException) { return Results.Problem("Current MCP policy administration is required to extend managed base policies.", statusCode: 403); }
        catch (IntegrationCredentialLifecycleException error) { return Results.Conflict(new { code = error.Code, detail = error.Message }); }
        catch (Exception error) when (IntegrationPairingFailureResponses.IsTransient(error))
        { return Results.Problem("Credential lifecycle service is temporarily unavailable. Retry the same request.", statusCode: 503); }
    }
}

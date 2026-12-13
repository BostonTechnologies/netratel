using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using NetRatel.API.Endpoints.Client;
using NetRatel.API.Security.Local;
using NetRatel.API.Services.ClusterOperations;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts;

namespace NetRatel.API.Endpoints;

internal static class ClusterOperationsEndpoints
{
    internal static void MapClusterOperations(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/cluster").RequireAuthorization("InteractiveAccount")
            .WithTags("Health");
        group.MapGet("/snapshot", SnapshotAsync).Produces<ClusterSnapshot>().Produces(503).Produces(403).Produces(400);
        group.MapGet("/stream", StreamAsync).Produces(200, contentType: "text/event-stream").Produces(429).Produces(403).Produces(400);
    }

    internal static async Task<bool> AuthorizedAsync(HttpContext http, CancellationToken ct)
    {
        if (!InstancePolicyAccountAdmission.TryInteractivePrincipal(http.User, out var id)) return false;
        var now = DateTimeOffset.UtcNow;
        if (long.TryParse(http.User.FindFirstValue("exp"), out var expiry) && expiry <= now.ToUnixTimeSeconds()) return false;
        var ticket = await http.AuthenticateAsync();
        if (ticket.Properties?.ExpiresUtc <= now) return false;
        await using var scope = http.RequestServices.CreateAsyncScope();
        if (http.User.HasClaim("auth_mode", "local"))
        {
            var users = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
            var userId = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
            var user = await users.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId, ct);
            if (user is null || !LocalSessionValidator.IsValid(http.User, user)) return false;
        }
        var access = scope.ServiceProvider.GetRequiredService<IEffectiveAccessService>();
        return await new InstancePolicyAccountAdmission(http, access, id!).IsCurrentAsync(ct);
    }

    private static async Task<IResult> SnapshotAsync(HttpContext http, ClusterMonitor monitor, int? minutes, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!await AuthorizedAsync(http, ct)) return Results.Forbid();
        if (minutes is not (null or 15 or 60 or 1440)) return Results.BadRequest();
        return monitor.Read(minutes ?? 15, true) is { } snapshot ? Results.Ok(snapshot) : Results.StatusCode(503);
    }

    private static async Task StreamAsync(HttpContext http, ClusterMonitor monitor, int? minutes, CancellationToken ct)
    {
        if (!await AuthorizedAsync(http, ct)) { http.Response.StatusCode = 403; return; }
        if (minutes is not (null or 15 or 60 or 1440)) { http.Response.StatusCode = 400; return; }
        if (!monitor.TrySubscribe()) { http.Response.StatusCode = 429; return; }
        try
        {
            http.Response.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-store, no-transform";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(8));
            long? sent = null;
            do
            {
                // A slow reader holds at most one frame. A skipped revision resends history.
                var frame = monitor.Read(minutes ?? 15, sent == null);
                if (frame != null && frame.Sequence != sent)
                {
                    if (sent.HasValue && frame.Sequence != sent + 1) frame = monitor.Read(minutes ?? 15, true)!;
                    var json = JsonSerializer.Serialize(frame, JsonSerializerOptions.Web);
                    await http.Response.WriteAsync($"id: {frame.Sequence}\ndata: {json}\n\n", ct);
                    sent = frame.Sequence;
                }
                else await http.Response.WriteAsync(": waiting\n\n", ct);
                await http.Response.Body.FlushAsync(ct);
            } while (await timer.WaitForNextTickAsync(ct) && await AuthorizedAsync(http, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (IOException) when (ct.IsCancellationRequested) { return; }
        finally { monitor.Unsubscribe(); }
    }
}

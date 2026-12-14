using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace NetRatel.Web.Services.Authentication;

public interface ILocalVerification
{
    Task<int> VerifyAsync(ElementReference form, CancellationToken cancellationToken);
}

internal sealed class LocalVerification(IJSRuntime js, BrowserSessionRenewalBroker broker,
    OperatorApiCredentialState credentials) : ILocalVerification
{
    public async Task<int> VerifyAsync(ElementReference form, CancellationToken cancellationToken)
    {
        var principal = credentials.GetBoundPrincipal(out var generation);
        if (principal?.FindFirstValue(ClaimTypes.NameIdentifier) is not { Length: > 0 } subject
            || !OperatorApiCredentialState.IsLocal(principal)) return 401;
        var id = broker.Begin(principal);
        try
        {
            var status = await js.InvokeAsync<int>("netratelSessionRenewal.verifyLocal", cancellationToken, form, id, subject);
            if (status != 204) return status;
            cancellationToken.ThrowIfCancellationRequested();
            if (broker.Take(id) is not { LocalCookieName: { } name } ticket) return 401;
            var updated = new OperatorApiCredential(OperatorApiCredentialKind.LocalSessionCookie, ticket.Value,
                ticket.ExpiresAt, name);
            return credentials.SetCredential(principal, updated, generation) ? 204 : 401;
        }
        finally { _ = broker.Take(id); }
    }
}

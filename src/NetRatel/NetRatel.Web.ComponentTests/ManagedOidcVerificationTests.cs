using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using NetRatel.Web.Services.Authentication;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class ManagedOidcVerificationTests
{
    [Fact]
    public void Protected_step_up_is_short_lived_and_bound_to_the_original_issuer_and_subject()
    {
        static ClaimsPrincipal User(string subject, string issuer = "https://issuer.example.test", string scheme = "Oidc") =>
            new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, subject, ClaimValueTypes.String, issuer)], scheme));
        var now = DateTimeOffset.UtcNow;
        var state = new AuthenticationProperties { RedirectUri = "/clients?tenantId=7" };
        var format = new PropertiesDataFormat(new EphemeralDataProtectionProvider().CreateProtector("lab-state"));
        Assert.True(ManagedOidcVerification.Accept(state, User("ordinary"), now));
        Assert.False(ManagedOidcVerification.Bind(state, User("operator", scheme: "NetRatelLocal"), now));
        Assert.True(ManagedOidcVerification.Bind(state, User("operator"), now));
        var protectedState = format.Protect(state);
        Assert.Null(format.Unprotect("invalid" + protectedState));
        Assert.False(ManagedOidcVerification.Accept(format.Unprotect(protectedState), User("other"), now));
        Assert.False(ManagedOidcVerification.Accept(format.Unprotect(protectedState), User("operator", "https://other.example.test"), now));
        Assert.False(ManagedOidcVerification.Accept(format.Unprotect(protectedState), User("operator"), now.AddSeconds(301)));
        var verified = Assert.IsType<AuthenticationProperties>(format.Unprotect(protectedState));
        Assert.True(ManagedOidcVerification.Accept(verified, User("operator"), now.AddSeconds(10)));
        Assert.Equal("/clients?tenantId=7", verified.RedirectUri);
        Assert.DoesNotContain(verified.Items.Keys, key => key.StartsWith("netratel.managed.", StringComparison.Ordinal));
    }
}

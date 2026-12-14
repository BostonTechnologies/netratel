using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.ServiceDefaults;
using NetRatel.Web.Services.Authentication;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class ManagedOidcVerificationTests
{
    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]
    [InlineData(true, "invalid", false)]
    [InlineData(true, "1", false)]
    public async Task Only_a_bound_interactive_provider_callback_can_issue_token_specific_policy_proof(
        bool challenged, string? providerAuthenticationTime, bool expected)
    {
        var proof = new ManagedPolicyProof(new EphemeralDataProtectionProvider());
        using var services = new ServiceCollection().AddSingleton(proof).BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        var identity = new ClaimsIdentity([new Claim("sub", "operator", ClaimValueTypes.String, "https://issuer.example.test")], "Oidc");
        if (providerAuthenticationTime is not null) identity.AddClaim(new Claim("auth_time", providerAuthenticationTime));
        var user = new ClaimsPrincipal(identity);
        var properties = new AuthenticationProperties();
        if (challenged) Assert.True(ManagedOidcVerification.Bind(properties, user, DateTimeOffset.UtcNow));
        properties.StoreTokens([new AuthenticationToken { Name = "access_token", Value = "synthetic-access" }]);
        var callback = new TicketReceivedContext(http, new AuthenticationScheme("Oidc", null, typeof(CookieAuthenticationHandler)),
            new RemoteAuthenticationOptions(), new AuthenticationTicket(user, properties, "Oidc"));
        await ManagedOidcVerification.TicketReceivedAsync(callback);
        var issued = properties.GetString(ManagedOidcVerification.PolicyProof);
        Assert.Equal(expected, proof.Matches(issued, "Bearer synthetic-access"));
        Assert.False(proof.Matches(issued, "Bearer another-token"));
    }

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

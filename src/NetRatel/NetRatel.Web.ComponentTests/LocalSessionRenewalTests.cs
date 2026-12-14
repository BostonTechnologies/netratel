using System.Security.Claims;
using NetRatel.Web.Services.Authentication;
using Xunit;

namespace NetRatel.Web.ComponentTests;

public sealed class LocalSessionRenewalTests
{
    [Fact]
    public void Local_renewal_is_bound_to_the_operator_scheme_expiration_and_one_use_correlation()
    {
        static ClaimsPrincipal Local(string id) => new(new ClaimsIdentity(
            [new Claim("auth_mode", "local"), new Claim(ClaimTypes.NameIdentifier, id)], "NetRatelLocal"));
        var broker = new BrowserSessionRenewalBroker();
        var nonce = broker.Begin(Local("current"));
        var expiry = DateTimeOffset.UtcNow.AddHours(1);
        Assert.False(broker.Complete(nonce, Local("different"), "fixture", expiry, "Local"));
        Assert.False(broker.Complete(nonce, Local("current"), "fixture", expiry));
        Assert.False(broker.Complete(nonce, Local("current"), "fixture", DateTimeOffset.UtcNow, "Local"));
        Assert.True(broker.Complete(nonce, Local("current"), "fixture", expiry, "Local"));
        Assert.False(broker.Complete(nonce, Local("current"), "second", expiry, "Local"));
        Assert.Equal("Local", broker.Take(nonce)?.LocalCookieName);
        Assert.Null(broker.Take(nonce));
        Assert.False(broker.Complete(nonce, Local("current"), "fixture", expiry, "Local"));
    }
}

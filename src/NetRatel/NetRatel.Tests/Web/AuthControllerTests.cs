using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using NetRatel.Web.Configuration;
using NetRatel.Web.Controllers;
using Xunit;

namespace NetRatel.Tests.Web;

public sealed class AuthControllerTests
{
    [Fact]
    public void Oidc_login_challenges_the_provider_neutral_scheme_and_preserves_a_local_return_url()
    {
        var result = CreateController().OidcLogin("/clients?status=online#latest").Should().BeOfType<ChallengeResult>().Subject;

        result.AuthenticationSchemes.Should().ContainSingle().Which.Should().Be("Oidc");
        result.Properties.Should().NotBeNull();
        result.Properties!.RedirectUri.Should().Be("/clients?status=online#latest");
    }

    [Fact]
    public void Managed_step_up_requests_a_fresh_provider_authentication()
    {
        var controller = CreateController();
        var redirect = Assert.IsType<RedirectToActionResult>(controller.OidcLogin("/clients?tenantId=7", stepUp: true));
        Assert.Equal(nameof(AuthController.VerifyOidc), redirect.ActionName);
        Assert.Equal("/clients?tenantId=7", redirect.RouteValues!["returnUrl"]);
        Assert.IsType<UnauthorizedResult>(controller.VerifyOidc("/clients?tenantId=7"));
        controller.HttpContext.User = new(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "operator"), new Claim("auth_mode", "local")], "NetRatelLocal"));
        Assert.IsType<UnauthorizedResult>(controller.VerifyOidc("/clients?tenantId=7"));
        controller.HttpContext.User = new(new ClaimsIdentity(
            [new Claim("sub", "operator", ClaimValueTypes.String, "https://issuer.example.invalid")], "Oidc"));
        var result = Assert.IsType<ChallengeResult>(controller.VerifyOidc("/clients?tenantId=7"));
        var properties = Assert.IsType<OpenIdConnectChallengeProperties>(result.Properties);

        Assert.Equal("login", properties.Prompt);
        Assert.Equal(TimeSpan.Zero, properties.MaxAge);
        Assert.Equal("/clients?tenantId=7", properties.RedirectUri);
    }

    [Theory]
    [InlineData("https://attacker.example.invalid")]
    [InlineData("//attacker.example.invalid")]
    [InlineData("/\\other.example.test")]
    [InlineData("/\t/other.example.test")]
    public void Oidc_login_rejects_non_local_return_urls(string returnUrl)
    {
        var result = CreateController().OidcLogin(returnUrl).Should().BeOfType<ChallengeResult>().Subject;

        result.Properties.Should().NotBeNull();
        result.Properties!.RedirectUri.Should().Be("/");
    }

    [Fact]
    public void Oidc_login_is_not_exposed_when_the_deployment_has_no_oidc_configuration()
    {
        CreateController(oidcConfigured: false).OidcLogin("/clients").Should().BeOfType<NotFoundResult>();
    }

    private static AuthController CreateController(bool oidcConfigured = true)
    {
        var configurationValues = oidcConfigured
            ? new Dictionary<string, string?> { ["Authentication:Oidc:Authority"] = "https://issuer.example.invalid" }
            : new Dictionary<string, string?>();

        var controller = new AuthController(
            null!,
            new ConfigurationBuilder().AddInMemoryCollection(configurationValues).Build(),
            null!,
            Options.Create(new MachineTokenOptions()),
            null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext(),
                RouteData = new RouteData()
            }
        };
        controller.Url = new UrlHelper(controller.ControllerContext);
        return controller;
    }
}

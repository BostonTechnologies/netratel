using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.RemoteSupport;
using Xunit;

namespace NetRatel.Tests.API;

public sealed class RemoteSupportV3ManagedDesktopPolicyTests
{
    [Fact]
    public void ViewRequiresTheExactCurrentEnrollmentAndLogon()
    {
        var now = DateTimeOffset.Parse("2026-12-04T17:00:00Z");
        var target = new RemoteSupportV3Target(3, new string('A', 64), 1);
        var enrollment = new RemoteSupportV3ManagedDesktopEnrollment(Guid.NewGuid(), target.WindowsSessionId,
            target.LogonFingerprint, false, now.AddMinutes(5));
        var policy = new RemoteSupportV3Policy { ManagedDesktop = enrollment };

        Assert.True(policy.AllowsViewFor(enrollment.Id, target, now));
        Assert.False(policy.AllowsViewFor(null, target, now));
        Assert.False(policy.AllowsViewFor(enrollment.Id, target with { WindowsSessionId = 4 }, now));
        Assert.False(policy.AllowsViewFor(enrollment.Id, target with { LogonFingerprint = new string('B', 64) }, now));
        Assert.False(policy.AllowsViewFor(enrollment.Id, target, enrollment.ExpiresAtUtc));
        Assert.False(policy.AllowsViewFor(Guid.NewGuid(), target, now));

        var attended = new RemoteSupportV3Policy(RemoteSupportAccessMode.AttendedControl);
        Assert.True(attended.AllowsViewFor(null, target, now));
        Assert.False(attended.AllowsViewFor(enrollment.Id, target, now));
    }

    [Theory]
    [InlineData(NetRatelPermissions.RemoteSupportManagedDesktop)]
    [InlineData(NetRatelPermissions.RemoteSupportManagedDesktopControl)]
    public void ManagedDesktopPermissionsCannotBeDelegated(string permission)
    {
        Assert.Throws<IntegrationCredentialGrantValidationException>(() =>
            IntegrationCredentialGrantValidator.ValidateGrantShape([new(41, permission)], []));
        Assert.Throws<IntegrationCredentialGrantValidationException>(() =>
            IntegrationCredentialGrantValidator.ValidateGrantShape([], [permission]));
    }
}

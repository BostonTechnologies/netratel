using System.Linq.Expressions;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

internal static class TenantRemoteSupportExtensions
{
    // Admission reads just these five columns. The settings editor already has a loaded tenant.
    public static readonly Expression<Func<Tenant, RemoteSupportExtensionSettings>> Projection = tenant =>
        new RemoteSupportExtensionSettings
        {
            AttendedPaste = tenant.RemoteSupportAttendedPaste,
            AttendedVoice = tenant.RemoteSupportAttendedVoice,
            ManagedDesktopPaste = tenant.RemoteSupportManagedDesktopPaste,
            WindowsPaste = tenant.RemoteSupportWindowsPaste,
            WindowsMicrophone = tenant.RemoteSupportWindowsMicrophone
        };

    public static readonly Func<Tenant, RemoteSupportExtensionSettings> Read = Projection.Compile();

    public static void Apply(Tenant tenant, RemoteSupportExtensionSettings settings)
    {
        tenant.RemoteSupportAttendedPaste = settings.AttendedPaste;
        tenant.RemoteSupportAttendedVoice = settings.AttendedVoice;
        tenant.RemoteSupportManagedDesktopPaste = settings.ManagedDesktopPaste;
        tenant.RemoteSupportWindowsPaste = settings.WindowsPaste;
        tenant.RemoteSupportWindowsMicrophone = settings.WindowsMicrophone;
    }
}

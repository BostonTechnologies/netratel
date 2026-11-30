using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Shared.Sensors;

public sealed partial class SensorProbeRunner
{
    private async Task<SensorProbeResult> ProbeTlsAsync(SensorEndpoint endpoint, SensorAddressPolicy policy,
        Func<CancellationToken, Task<bool>> isCurrent, long started, CancellationToken ct)
    {
        var connected = await ConnectAsync(endpoint, policy, isCurrent, ct).ConfigureAwait(false);
        await using var connection = connected.Stream;
        DateTimeOffset? expires = null;
        SslPolicyErrors policyErrors = SslPolicyErrors.None;
        await using var tls = new SslStream(connection, leaveInnerStreamOpen: true, (_, certificate, _, errors) =>
        {
            policyErrors = errors;
            if (certificate is X509Certificate2 leaf)
            {
                expires = new DateTimeOffset(leaf.NotAfter).ToUniversalTime();
            }
            else if (certificate is not null)
            {
                using var loaded = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                expires = new DateTimeOffset(loaded.NotAfter).ToUniversalTime();
            }
            return errors == SslPolicyErrors.None;
        });
        var authenticated = true;
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = endpoint.Host, CertificateChainPolicy = CertificatePolicy()
            }, ct).ConfigureAwait(false);
        }
        catch (AuthenticationException) { authenticated = false; }
        var remaining = (expires - _timeProvider.GetUtcNow())?.TotalDays;
        var measurement = Elapsed(started) with
        {
            ConnectMilliseconds = connected.Milliseconds,
            CertificateExpiresAtUtc = expires,
            CertificateDaysRemaining = remaining
        };
        if (remaining <= 0) return Down(SensorFailure.CertificateExpired, measurement);
        if ((policyErrors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
            return Down(SensorFailure.TlsNameMismatch, measurement);
        return authenticated ? Up(measurement) : Down(SensorFailure.TlsUntrusted, measurement);
    }

    private static X509ChainPolicy CertificatePolicy()
    {
        // AIA downloads would let a remote certificate initiate a second outbound connection.
        var policy = new X509ChainPolicy { DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck };
        policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        return policy;
    }
}

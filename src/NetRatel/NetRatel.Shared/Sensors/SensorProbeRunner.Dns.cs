using System.Net;
using DnsClient;
using DnsClient.Protocol;
using NetRatel.Shared.Contracts.Sensors;

namespace NetRatel.Shared.Sensors;

public sealed partial class SensorProbeRunner
{
    private async Task<SensorProbeResult> ProbeDnsAsync(DnsSensorTarget target, SensorTargetApproval approval,
        SensorAddressPolicy policy, Func<CancellationToken, Task<bool>> isCurrent, long started, CancellationToken ct)
    {
        if (approval.DnsResolver is not { } configured) return Unknown(SensorFailure.PolicyDenied);
        var resolver = SensorTargetPolicy.ParseResolver(configured);
        if (!policy.AllowsAddress(resolver) || !await isCurrent(ct).ConfigureAwait(false))
            return Unknown(SensorFailure.PolicyDenied);
        var lookup = new LookupClient(new LookupClientOptions(new IPEndPoint(resolver, 53))
        {
            AutoResolveNameServers = false,
            UseCache = false,
            UseTcpFallback = false,
            EnableAuditTrail = false,
            Retries = 0,
            ThrowDnsErrors = false,
            ContinueOnDnsError = false
        });
        IDnsQueryResponse response;
        try { response = await lookup.QueryAsync(target.Host + ".", (QueryType)target.RecordType, QueryClass.IN, ct).ConfigureAwait(false); }
        catch (DnsResponseException error)
        {
            ct.ThrowIfCancellationRequested();
            return Down(error.Code == DnsResponseCode.ConnectionTimeout ? SensorFailure.TimedOut :
                SensorFailure.DnsServerFailure, Elapsed(started));
        }
        var measurements = Elapsed(started);
        if (response.Header.ResponseCode == DnsHeaderResponseCode.NotExistentDomain)
            return Down(SensorFailure.NameNotFound, measurements);
        if (response.Header.ResponseCode != DnsHeaderResponseCode.NoError || response.Header.ResultTruncated ||
            response.Answers.Count > SensorLimits.MaximumDnsAnswers)
            return Down(SensorFailure.DnsServerFailure, measurements);
        var records = response.Answers.Where(record => (int)record.RecordType == (int)target.RecordType).ToArray();
        measurements = measurements with { DnsAnswers = records.Length };
        if (records.Length == 0) return Down(SensorFailure.NameNotFound, measurements);
        return target.ExpectedValue is not { } expected || records.Any(record => MatchesRecord(record, expected))
            ? Up(measurements) : Down(SensorFailure.AssertionFailed, measurements);
    }

    private static bool MatchesRecord(DnsResourceRecord record, string expected) => record switch
    {
        ARecord a => IPAddress.TryParse(expected, out var address) && address.Equals(a.Address),
        AaaaRecord aaaa => IPAddress.TryParse(expected, out var address) && address.Equals(aaaa.Address),
        CNameRecord cname => SameName(cname.CanonicalName.Value, expected),
        MxRecord mx => SameName(mx.Exchange.Value, expected),
        TxtRecord txt => StringComparer.Ordinal.Equals(string.Concat(txt.Text), expected),
        _ => false
    };

    private static bool SameName(string actual, string expected) =>
        StringComparer.OrdinalIgnoreCase.Equals(actual.TrimEnd('.'), expected.TrimEnd('.'));
}

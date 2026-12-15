using System.Globalization;
using System.Text;
using System.Text.Json;
using AutomationTrace;
using AutomationTrace.Contracts;
using NetRatel.Application.RatelDesk;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Infrastructure.RatelDesk;

public static partial class ReceiverWireValidation
{
    public const string QueueContract = "rateldesk.incident-create.v3";
    public const string QueueCapabilitiesPath = "/api/v1/integrations/netratel/queue-capabilities";
    public const string QueueSearchPath = "/api/v1/integrations/netratel/queues";
    public const string QueueCreatePath = "/api/v1/integrations/netratel/queued-incidents";
    public const string QueueReceiptPath = "/api/v1/integrations/netratel/queue-receipt";

    // The v3 wire schema wraps the unchanged v2 incident. These options match the v2 serializer.
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    internal sealed record QueuedIncident(string ContractVersion, string AssignedSupportGroupId, AutomationIncidentCreate Incident);
    internal const int MaximumQueuedRequestBytes = 131_072;

    internal static string QueueFingerprint(AutomationIncidentCreate incident, string groupId) =>
        Application.Flows.FlowContractValidation.Hash(Encoding.UTF8.GetBytes(
            $"{QueueContract}\n{AutomationTraceValidation.Fingerprint(incident)}\n{groupId}"));

    internal static AutomationIncidentCreate? PreparedPresentation(RatelDeskReceiverPreparationV2 prepared)
    {
        if (prepared.PresentationContract == AuthoredIncidentContract.Version)
        {
            var value = AuthoredPayload(prepared);
            return new(value.ContractVersion, value.Target, value.Presentation, value.Context);
        }
        if (prepared.AssignedSupportGroupId is null)
            return JsonSerializer.Deserialize<AutomationIncidentCreate>(prepared.ExactCreateBodyJson, AutomationTraceValidation.Json);
        var queued = JsonSerializer.Deserialize<QueuedIncident>(prepared.ExactCreateBodyJson, AutomationTraceValidation.Json);
        return queued is not null && queued.ContractVersion == QueueContract &&
            queued.AssignedSupportGroupId == prepared.AssignedSupportGroupId ? queued.Incident : null;
    }

    internal static RatelDeskQueueCapability QueueCapability(byte[] body, RatelDeskSemanticPeer peer)
    {
        RequirePeer(peer);
        using var doc = Parse(body);
        var root = doc.RootElement;
        Equal(Text(root, "contractVersion"), QueueContract);
        ReceiverIdentity(root, peer.ReceiverInstanceId);
        Equal(Text(root, "sourceInstanceId"), peer.SourceInstanceId.ToString("D"));
        Equal(Text(root, "sourceNamespaceId"), peer.SourceNamespaceId.ToString("D"));
        Equal(Text(root, "organizationId"), peer.OrganizationId);
        Equal(Text(root, "customerId"), peer.CustomerId);
        Equal(Text(root, "sourceHeader"), "X-NetRatel-Source-Instance");
        Equal(Text(root, "keyHeader"), "Idempotency-Key");

        string BoundPath(string name, string expected)
        {
            var uri = new Uri(Endpoint(peer.ApiBaseUrl, expected));
            Equal(Text(root, name), uri.AbsolutePath);
            return uri.AbsoluteUri;
        }

        return new(BoundPath("queuePath", QueueSearchPath), BoundPath("createPath", QueueCreatePath),
            BoundPath("receiptPath", QueueReceiptPath));
    }

    internal static bool ValidQueueCapability(RatelDeskQueueCapability? value, RatelDeskSemanticPeer peer) =>
        value is not null && value.QueueEndpoint == Endpoint(peer.ApiBaseUrl, QueueSearchPath) &&
        value.CreateEndpoint == Endpoint(peer.ApiBaseUrl, QueueCreatePath) &&
        value.ReceiptEndpoint == Endpoint(peer.ApiBaseUrl, QueueReceiptPath);

    internal static string QueueSearchEndpoint(string endpoint, string? q, string? id, int take)
    {
        if (q?.Length > RatelDeskSupportGroup.MaximumSearchLength || q?.Any(char.IsControl) == true ||
            id is not null && !RatelDeskSupportGroup.ValidId(id) || take is < 1 or > RatelDeskSupportGroup.MaximumResults)
            throw new ArgumentException("queue-query-invalid");
        return endpoint + "?take=" + take.ToString(CultureInfo.InvariantCulture) +
            (q is null ? "" : "&q=" + Uri.EscapeDataString(q)) +
            (id is null ? "" : "&id=" + id);
    }

    internal static IReadOnlyList<RatelDeskSupportGroup> QueueResults(byte[] body, string? id, int take)
    {
        using var doc = Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() > take)
            throw new InvalidDataException("receiver-queue-response-unverified");
        var groups = doc.RootElement.EnumerateArray().Select(item =>
            new RatelDeskSupportGroup(Text(item, "id"), Text(item, "name"))).ToArray();
        if (groups.Any(group => !group.IsValid() || (id is not null && group.Id != id)) ||
            groups.Select(group => group.Id).Distinct(StringComparer.Ordinal).Count() != groups.Length)
            throw new InvalidDataException("receiver-queue-response-unverified");
        return groups;
    }

    // Only the authorized fixed queue path can carry query parameters. Rebuild its canonical URL
    // so a lookup can never supply a second path, fragment, extra arguments or an alternate authority.
    internal static bool ValidQueueSearchEndpoint(string api, string endpoint)
    {
        var path = Endpoint(api, QueueSearchPath);
        if (!endpoint.StartsWith(path + "?take=", StringComparison.Ordinal)) return false;
        var parts = endpoint[(path.Length + 1)..].Split('&', 4);
        if (parts.Length > 3 || !int.TryParse(parts[0].AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var take))
            return false;
        var q = parts.FirstOrDefault(part => part.StartsWith("q=", StringComparison.Ordinal));
        var id = parts.FirstOrDefault(part => part.StartsWith("id=", StringComparison.Ordinal));
        try
        {
            return endpoint == QueueSearchEndpoint(path, q is null ? null : Uri.UnescapeDataString(q[2..]), id?[3..], take);
        }
        catch (ArgumentException) { return false; }
    }
}

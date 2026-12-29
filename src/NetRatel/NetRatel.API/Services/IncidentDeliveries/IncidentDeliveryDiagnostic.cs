namespace NetRatel.API.Services.IncidentDeliveries;

internal static class IncidentDeliveryDiagnostic
{
    public static string SafeCode(string? code) =>
        code is { Length: > 0 and <= 128 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? code : "delivery-failed";

    public static string Explain(string code) => code switch
    {
        "connector-disabled" => "The historical connector is disabled. Test an approved binding and review the published flow.",
        "connector-revision-unavailable" or "connector-revision-conflict" => "The pinned connector revision is unavailable. Compare it with the current revision.",
        "connector-owner-authority-denied" or "connector-current-authority-denied" or "receiver-current-authority-denied"
            or "receiver-auth-rejected" or "receiver-current-profile-denied" => "Check the connector owner, approved service credential and tenant source grant.",
        "receiver-current-target-rejected" or "target-not-authorized" => "Verify the organization, customer, assignee and categories on the paired tenant mapping.",
        "receiver-readiness-required" or "receiver-readiness-expired" or "receiver-paired-grant-changed" => "Run a connection test to verify the current mapping and grant.",
        "queue-not-authorized" or "receiver-queue-authority-denied" => "Review the RatelDesk source allowlist and confirm the group is enabled for the mapped organization.",
        "receiver-queue-capability-unsupported" or "receiver-capability-drift" or "receiver-queue-capability-drift" => "Verify the receiver version and its advertised contract for this route.",
        "incident-presentation-peer-incompatible" => "Check that RatelDesk advertises the typed incident presentation and a valid HTTPS Web origin.",
        "invalid-queue-request" or "invalid-incident-target" or "incident-presentation-rejected" => "Review the destination, assignment and incident template on the published action.",
        "receiver-rate-limited" or "connector-busy" => "The connector or receiver is busy. Review readiness before retrying.",
        "receiver-queue-lookup-unavailable" => "The paired receiver could not verify the selected queue. Check connectivity and repeat the review.",
        "receiver-dns-unavailable" or "receiver-tls-unverified" or "receiver-transport-unavailable" or
            "receiver-operation-interrupted" or "receiver-preparation-interrupted" => "Check receiver DNS, TLS and connectivity, then test the connector.",
        "receiver-commit-unconfirmed" or "receiver-receipt-unverified" => "Delivery may have committed. Retry starts with an authenticated receipt lookup.",
        "historical-receiver-evidence-unavailable" => "The original wire request or receiver identity could not be verified. Review the receiver before discarding the work item.",
        "receiver-continuity-unverified" => "The new binding could not be verified as the original receiver, source and destination.",
        "automatic-replay-horizon-exhausted" or "delivery-horizon-exhausted-unknown" or "action-budget-exhausted" =>
            "The original request's resend window or attempt limit has expired.",
        "delivery-resend-window-expired" => "The original resend window expired. Review the delivery for an audited disposition.",
        "delivery-attempt-limit-reached" => "The delivery reached its attempt limit. Review the delivery for an audited disposition.",
        "receiver-receipt-retention-expired" => "The resend window and the receiver's guaranteed receipt retention have expired. Check RatelDesk before discarding the work item.",
        "late-first-delivery-available" => "The resend window expired before any request was sent. You can review and authorize a first delivery.",
        "late-first-delivery-unavailable" => "A late first delivery requires an expired window and durable evidence that no request could have committed. Review the retained work item.",
        "late-first-delivery-connection-mismatch" => "Use the current approved configuration of the original System Connection for a late first delivery.",
        "receiver-queue-check-invalid" => "Preparation stopped while checking the selected queue. Verify the queue and its approval.",
        "receiver-presentation-invalid" => "Preparation stopped while validating the incident template and its source evidence. Review the pinned report and execution details.",
        "receiver-payload-binding-invalid" or "invalid-incident-payload" => "The incident payload could not be bound to the reviewed action. Check the source, mapping and destination.",
        "receiver-preparation-invalid" => "The incident could not be prepared. Check the action’s report template and execution evidence before retrying.",
        "delivery-parent-terminal" => "The Flow ended before this action reached a final state. Automatic delivery has stopped. Reconcile the run and receiver evidence before taking further action.",
        "delivery-active" => "The action is still running or has a queued retry.",
        "delivery-resolved" => "This action already has a manual resolution.",
        "preview-changed" => "The delivery or reviewed binding changed. Refresh the preview.",
        "rearm-duplicate-risk" => "Another incident was accepted or could still have committed for this occurrence. Review its receipt and history.",
        "rearm-published-binding-required" => "Publish the corrected flow and bind the active monitoring rule to that version.",
        "rearm-connector-unready" => "Verify the connector and any approved support group on the corrected published version.",
        "monitoring_occurrence_replaced" or "monitoring_occurrence_closed" => "The selected occurrence has ended or been replaced. Refresh the worklist.",
        "monitoring_configuration_conflict" or "monitoring_operator_conflict" or "monitoring_series_conflict" =>
            "Monitoring changed after the preview. Review the current occurrence and rule.",
        "delivery-authority-denied" => "The action requires current tenant, source and delivery resolution permissions.",
        "delivery-not-found" => "This delivery is unavailable in the selected tenant.",
        "retry-queued" => "Recovery is queued. Refresh the delivery to see its result.",
        "incident-receipt-verified" => "The receiver confirmed the incident and its original acceptance receipt.",
        "delivery-discarded" => "Discarded with the original delivery evidence retained.",
        "delivery-discarded-unknown" => "Discarded with an uncertain delivery outcome retained.",
        "alert-cleared" => "The selected alert was cleared. A new occurrence requires fresh qualifying telemetry and the configured hold duration.",
        "review-ready" => "The delivery is eligible for the reviewed operation.",
        _ => "Review the historical failure, current connector and receiver evidence before deciding how to resolve this delivery."
    };
}

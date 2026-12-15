namespace NetRatel.Shared.Contracts.Flows;

public static partial class FlowOverhaulTemplates
{
    public const string Blank = "blank";
    public const string JobFailureNotification = "job-failure-notification";
    public const string RequestFailureNotification = "request-failure-notification";
    public const string RequestFailureIncident = "request-failure-incident";
    public const string JobFailureInvestigation = "job-failure-investigation";
    public const string AlertInvestigation = "alert-investigation";

    public static FlowTemplateDescriptorDto BlankFlow =>
        new(Blank, "Blank flow", "Start with an empty canvas.", FlowLimits.SchemaVersion, []);

    private static FlowTemplateDescriptorDto[] FailureStarters() =>
    [
        new(JobFailureNotification, "Job failure to notification",
            "Send a notification with the selected job's name and run reference after a confirmed failure.", 2, ["Select job definitions", "Notification destinations"])
        { Category = "Jobs", Trigger = "Selected job failed", ActionSummary = "Map the job run context and send a notification" },
        new(RequestFailureNotification, "Request failure to notification",
            "Send a notification with the request reference after a confirmed failure.", 2, ["Review request scope", "Notification destinations"])
        { Category = "Requests", Trigger = "Request failed", ActionSummary = "Map the request context and send a notification" },
        new(RequestFailureIncident, "Request failure to RatelDesk incident",
            "Create a RatelDesk incident with the request reference and available job execution context.", 2, ["Review request scope", "RatelDesk connection"])
        { Category = "Requests", Trigger = "Request failed", ActionSummary = "Map the request evidence and create an incident" },
        new(JobFailureInvestigation, "Job failure to AI investigation and incident",
            "Investigate a selected job failure and escalate with the actual investigation disposition.", 2,
            ["Select job definitions", "AI connection and supported investigation policy", "RatelDesk connection"])
        { Category = "Jobs", RequiresAi = true, Trigger = "Selected job failed", ActionSummary = "Investigate and create a RatelDesk incident" },
        new(AlertInvestigation, "Monitoring alert to AI investigation and incident",
            "Investigate monitoring evidence and create a RatelDesk incident with the investigation disposition.", 2,
            ["AI connection and supported investigation policy", "RatelDesk connection"])
        { Category = MonitoringCategory, RequiresAi = true, Trigger = "Monitoring alert", ActionSummary = "Investigate and create a RatelDesk incident" }
    ];

    private static FlowGraphDto FailureDelivery(FlowExecutionSourceKind family, FlowNodeKind destination)
    {
        var isJob = family == FlowExecutionSourceKind.Job;
        var source = Trigger(isJob ? "Selected job failed" : "Request failed", [family], [FlowExecutionOutcome.Failed], isJob);
        var evidence = Map("Map the confirmed failure", 340, 100) with
        {
            Mapping = new(isJob ? "Job failed: {definitionName}" : "Request {executionId} failed",
                "Definition: {definitionName}\nExecution: {executionId}\nReference: {executionLink}\nTarget: {targetName}\nStatus: {rawStatus}\nReason: {reason}")
        };
        var action = Node(destination, destination == FlowNodeKind.ActionGroup ? "Configure failure notifications" : "RatelDesk: Create incident", 660, 100);
        return Graph([source, evidence, action],
            [Edge(source, FlowNodeCatalogue.Event, evidence), Edge(evidence, FlowNodeCatalogue.Result, action)]);
    }

    private static FlowGraphDto InvestigationEscalation(bool monitoring)
    {
        var source = monitoring ? Node(FlowNodeKind.AlertRaised, "Monitoring alert raised", 20, 100) :
            Trigger("Selected job failed", [FlowExecutionSourceKind.Job], [FlowExecutionOutcome.Failed], selected: true);
        var investigation = Node(FlowNodeKind.InvestigateWithAi, "Investigate the original evidence", 340, 100);
        var title = monitoring ? "Monitoring alert: {alertTitle}" : "Job failed: {definitionName}";
        var original = monitoring ? "Alert: {alertDetails}\nClient: {clientName}\nAlert reference: {alertUrl}" :
            "Run: {executionId}\nReference: {executionLink}\nStatus: {rawStatus}\nReason: {reason}";
        var findings = Map("Map completed investigation", 660, 100) with
        {
            Mapping = new(title, original + "\nInvestigation: {aiStatus}\nFindings: {aiSummary}")
        };
        var unavailable = Map("Escalate with original evidence", 660, 420) with
        {
            Mapping = new(title, original + "\nInvestigation outcome: {aiStatus}\nNo confirmed investigation findings are available.")
        };
        var incident = Node(FlowNodeKind.CreateIncident, "RatelDesk: Create incident", 980, 240);
        return Graph([source, investigation, findings, unavailable, incident],
            [Edge(source, FlowNodeCatalogue.Event, investigation),
             .. Outcomes(investigation, unavailable).Select(edge => edge.SourcePort == FlowNodeCatalogue.Succeeded
                 ? edge with { TargetNodeId = findings.Id } : edge),
             Edge(findings, FlowNodeCatalogue.Result, incident), Edge(unavailable, FlowNodeCatalogue.Result, incident)]);
    }
}

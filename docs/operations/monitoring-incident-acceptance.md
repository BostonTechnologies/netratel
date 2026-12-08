# Monitoring incident delivery acceptance

Use an isolated NetRatel instance, an isolated RatelDesk instance and two synthetic tenants. Record both builds and deployment digests, PostgreSQL migration heads, replica identities and the start time. The isolated setup needs two enrolled Linux clients and a separate writable test filesystem on each client. Use two independent RatelDesk organizations, customers and named queues. Keep credentials in the lab's secret store and record only their approved identity references.

## Start with a release-candidate smoke

Run the actual source-pair smoke from the lab controller. Install the .NET SDK pinned by each checkout, Docker, Python 3, OpenSSL and Node.js 20 or later with npm. The source-pair runner installs its pinned Playwright and browser, exercises both products and writes a commit-bound acceptance receipt. It cleans up its own stack. Run the soak on a separate persistent lab using the approved release candidate and its normal compose files. [Source-pair acceptance runner](../../tools/testing/pairing/README.md) · [NetRatel install guide](../deployment/SELF_HOSTING.md)

```bash
export NETRATEL_PAIRING_SOURCE_ROOT=/srv/lab/source/netratel
export RATELDESK_PAIRING_SOURCE_ROOT=/srv/lab/source/rateldesk
export NETRATEL_PAIRING_RUNTIME_ROOT=/srv/lab/checks/pairing-candidate
export PAIRING_REQUIRE_CLEAN_SOURCE=1
export PAIRING_AUTOMATION_TRACEABILITY=1
bash "$NETRATEL_PAIRING_SOURCE_ROOT/tools/ci/run-pairing-acceptance.sh"
```

## Configure the two tenants

1. In each tenant, pair exactly one RatelDesk organization and customer. Enable incident creation. Approve one named queue and record its exact ID. In **System Connections**, verify the connection. Record `connector_readiness` and `connector_impact` for the connector.
2. Publish an alert-to-incident Flow using that connector and queue. Add a CPU rule scoped to the tenant's lab client with breach above 80%, recovery below 55%, 30-second holds and a 120-second freshness budget. Add a disk free percent rule for `/mnt/netratel-lab` with breach below 25%, recovery above 45%, 60-second holds and a 180-second freshness budget. Select **Follow active** for both rules. If disk filters exclude the lab volume, include only its exact mount and filesystem. Record each rule's evaluation revision, execution principal, Flow ID and active version from `flow_binding`.
3. Add one narrow tenant credential for management reads, and an approved identity for unattended execution. In a separate integration profile for each tenant, read its binding and connector readiness. Attempt the same reads for the other tenant with that profile and require access denial without returned resource data. Run `test_incident_connector` and compare persisted readiness before and after. Run confirmed `verify_incident_connector` at the reviewed revision with management authority and verify a new observation. Repeat with a read-only profile and require denial.
4. Configure notifications and any other Flow actions against lab-only destinations. For a multi-action test, use two independent incident actions and one notification or harmless script action with a unique lab marker. Record the expected set of action IDs for each event.

## Reproduce the publication failure and correct the route

The beta.36 API at commit `145dd016aae624e961a42befc14eaa966c5aa651` was reproduced with an isolated PostgreSQL database and a schema-two monitoring draft. The draft pinned connector revision 1 while the fixture's approved connector was at revision 2. The following capture uses the same saved draft for both requests.

```http
GET /api/v1/tenants/17/flows/{flowId}/draft/incident-route-validation
{"valid":true,"issues":[]}

POST /api/v1/tenants/17/flows/{flowId}/publish
{"expectedRevision":2}

HTTP/1.1 409 Conflict
{"code":"connector-revision-conflict"}
```

Beta.36 publication rejected the connector pin after the draft revision matched. Its Web client treated the unrecognized 409 as a concurrent edit. The editor also rejected an unchanged save that correctly returned the existing draft revision. The revised API checks the operational route during validation and checks it again within publication. A layout-only save may advance the draft revision and reuse an immutable publication. The publication response identifies the accepted draft separately from the version's original provenance. [Beta.36 publication source](https://github.com/BostonTechnologies/netratel/blob/145dd016aae624e961a42befc14eaa966c5aa651/src/NetRatel/NetRatel.Infrastructure/Flows/FlowPersistenceService.PublishV2.cs#L56-L74) · [Beta.36 Web response mapping](https://github.com/BostonTechnologies/netratel/blob/145dd016aae624e961a42befc14eaa966c5aa651/src/NetRatel/NetRatel.Web/Services/Flows/FlowApiService.cs#L53-L80)

A parent refresh can complete after a save while carrying an older draft revision. The editor keeps the latest accepted revision and retains canvas changes that arrive after capture. When a publish response is lost, it reads the exact active version and checks it against the submitted draft before showing a confirmed receipt.

1. On the Operations Dashboard or incident-delivery worklist, open **Review flow** for the rule. Inspect the effective publication and the active version. If the effective version is healthy and the active version has the wrong destination, keep the effective pin during repair.
2. Read connector impact and readiness. Verify the connector in **System Connections** at the current revision, then read back readiness. Review the exact receiver organization and approved queue.
3. In the Flow editor select the incident action and review the current target. For the same connector identity, use **Use updated target** to advance the pin while keeping the selected template and queue. For a different identity, review and explicitly reselect the approved presentation and queue from that connector.
4. In one browser session, enable **Use human summary and source relations**, select the matching report template and apply it. Open **Preview report**. Save, validate, publish, and open the exact version from the **View v…** link. Repeat with **Save and publish**. Record the graph, action, connector revision, queue, template, validation outcome and publication receipt for both paths.
5. Open **Review binding** in the dashboard, worklist or Monitoring rule list. Inspect the effective version and the exact active version before confirming. Submit a reason for each selected rule. Re-read its policy, active version, execution identity, evaluation revision, targets, conditions and hold times. Run another delivery health read after the last selected rule migrates.

### Rehearse the four existing bindings

Use a separate snapshot of the two lab tenants to exercise legacy pins. Use observed revision numbers if setup yields different sequences. Begin with two blocked routes in tenant A, one blocked route in tenant B and one retained failed run in tenant A. Use a distinct retired connector and a distinct test organization in tenant B.

| Rule | Initial binding | Required read-back |
| --- | --- | --- |
| Tenant A CPU and disk | Both pin v1, whose incident action uses connector revision 2. The same approved connector is ready at revision 4. | Advance the draft pin to revision 4 while preserving the template and queue. Validate and publish once. Migrate the CPU and disk rules separately and read the new configuration revision between confirmations. Both follow the corrected active publication. The old failed run remains in the worklist. |
| Tenant B CPU | The rule pins v2, which uses the retired connector. Active v3 uses the approved tenant B organization and queue. | Review v3 and migrate the CPU rule. The effective version is v3 and the rule has no blocked route. |
| Tenant B disk | The rule pins healthy v6. Active v7 uses the test organization. | Confirm that migration to v7 is denied and the v6 pin is intact. Select the approved tenant B connector and verify the intended presentation and queue. Publish the repaired version, then review and migrate the disk rule. |

Read route health in both tenants and require zero blocked routes. Raise fresh CPU and disk breaches after the last migration. Inspect separate RatelDesk organization and queue views and record one verified receipt per eligible action.

### CLI and REST

Run these commands from the approved lab controller using the paired tenant CLI profile. Install the `netratel` CLI and `jq` using the lab's package sources. Obtain the exact IDs and revisions from the read and review steps. Use a fresh draft revision after every confirmed response.

```bash
netratel flows connector-impact --tenant-id "$LAB_TENANT" --connector-id "$CONNECTOR"
netratel flows connector-readiness --tenant-id "$LAB_TENANT" --connector-id "$CONNECTOR"
netratel flows get --tenant-id "$LAB_TENANT" --flow-id "$FLOW"
netratel monitoring flow-binding --tenant-id "$LAB_TENANT" --rule-id "$RULE"

jq -n --arg expected "$CONNECTOR_REVISION" '{expectedRevision:$expected}' > verify.json
netratel flows verify-incident-connector --tenant-id "$LAB_TENANT" --connector-id "$CONNECTOR" --body-file verify.json
netratel flows verify-incident-connector --tenant-id "$LAB_TENANT" --connector-id "$CONNECTOR" --body-file verify.json --confirm
netratel flows connector-readiness --tenant-id "$LAB_TENANT" --connector-id "$CONNECTOR"

jq -n --arg draft "$DRAFT_REVISION" --arg action "$ACTION" --arg connector "$CONNECTOR" \
  --arg rev "$CONNECTOR_REVISION" '{expectedRevision:$draft,actionId:$action,connectorId:$connector,expectedConnectorRevision:$rev}' > target.json
netratel flows set-incident-connector --tenant-id "$LAB_TENANT" --flow-id "$FLOW" --body-file target.json
netratel flows set-incident-connector --tenant-id "$LAB_TENANT" --flow-id "$FLOW" --body-file target.json --confirm
netratel flows get --tenant-id "$LAB_TENANT" --flow-id "$FLOW"
```

Changing the connector ID clears the previous receiver's queue and template selection. Use `flows support-groups` to look up the approved queue on the replacement connector. Read `GET /api/v2/tenants/{tenantId}/connectors/rateldesk/{connectorId}/incident-templates` with tenant management authority to obtain the intended template's full current `presentation` reference. In the Web editor select and preview both choices, or use `flows set-support-group` with `expectedRevision`, `actionId` and `supportGroupId`. Re-read the full draft after that write. For `flows save-draft`, keep the existing `name` and `graph`, set `expectedRevision` to the fresh revision, and set `incidentPresentation` on the exact action to the catalogue reference. Preview and confirm each write. [CLI and MCP guide](../integrations/CLI_AND_MCP.md#rateldesk-destinations-and-incident-delivery-recovery)

Re-read the completed draft and set `REVIEWED_DRAFT_REVISION` after the last write. Confirm publication only after valid route validation. Then read the rule binding again and populate the four expected values for the migration from that response.

```bash
netratel flows validate-draft-routes --tenant-id "$LAB_TENANT" --flow-id "$FLOW"
jq -n --arg revision "$REVIEWED_DRAFT_REVISION" '{expectedRevision:$revision}' > publication.json
netratel flows publish-v2 --tenant-id "$LAB_TENANT" --flow-id "$FLOW" --body-file publication.json
netratel flows publish-v2 --tenant-id "$LAB_TENANT" --flow-id "$FLOW" --body-file publication.json --confirm
netratel monitoring flow-binding --tenant-id "$LAB_TENANT" --rule-id "$RULE"

jq -n --arg rule "$RULE_REVISION" --arg config "$CONFIGURATION_REVISION" \
  --arg pinned "$PINNED_VERSION" --arg active "$ACTIVE_VERSION" \
  '{expectedRuleRevision:$rule,expectedConfigurationRevision:$config,expectedPinnedVersionId:$pinned,expectedActiveVersionId:$active,reason:"Reviewed approved receiver and queue"}' > follow.json
netratel monitoring follow-active --tenant-id "$LAB_TENANT" --rule-id "$RULE" --body-file follow.json
netratel monitoring follow-active --tenant-id "$LAB_TENANT" --rule-id "$RULE" --body-file follow.json --confirm
netratel monitoring flow-binding --tenant-id "$LAB_TENANT" --rule-id "$RULE"
netratel flows incident-delivery-health --tenant-id "$LAB_TENANT"
```

For REST use the same typed body. The Flow routes live under `/api/v1/tenants/{tenantId}/flows`. Read `GET /connectors/{connectorId}/dependencies`, `GET /connectors/{connectorId}/readiness` and `GET /{flowId}/draft/incident-route-validation`. Apply `PUT /{flowId}/draft/incident-connector` and `POST /{flowId}/publish` only after reviewing the matching request. Persist verification with `POST /api/v2/tenants/{tenantId}/connectors/rateldesk/{connectorId}/connection-test?expectedRevision={revision}`. The monitoring routes under `/api/v2/tenants/{tenantId}/monitoring` are `GET /rules/{ruleId}/flow-binding` and `POST /rules/{ruleId}/follow-active`. [CLI profiles and setup](../integrations/CLI_AND_MCP.md#explicit-setup-and-profiles)

### MCP

Read `netratel_flows/connector_impact`, `connector_readiness` and `incident_delivery_health`, and `netratel_monitoring/flow_binding` with the exact reviewed tenant and resource IDs. For a write, supply the typed CLI body above as `request.data`. Start with `confirm: false`, compare the target and required permissions, then repeat with `confirm: true` after approval.

```json
{
  "operation": "set_incident_connector",
  "request": {
    "tenantId": 17,
    "flowId": "11111111-1111-4111-8111-111111111111",
    "data": {
      "expectedRevision": 6,
      "actionId": "22222222-2222-4222-8222-222222222222",
      "connectorId": "33333333-3333-4333-8333-333333333333",
      "expectedConnectorRevision": 4
    }
  },
  "confirm": false
}
```

Use `verify_incident_connector` with `request.connectorId` and `data.expectedRevision`, `publish_v2` with `request.flowId` and `data.expectedRevision`, and `follow_active` with `request.ruleId` and the four reviewed fences plus a reason. Test admission with permitted and denied isolated principals. After each confirmed write, independently read back the connector, draft, version or rule. [HTTP MCP operations](../mcp-http/README.md#rateldesk-support-groups-and-delivery-recovery)

### Rollback

Before repair, retain the exact published version IDs, approved destination, template and queue, execution identity and evaluation revisions. Roll back a reviewed rule by pinning the prior immutable version only if its receiver remains verified at that pin. If the prior receiver is blocked, publish a reviewed corrected draft and pin that safe version. Use a fresh configuration revision and a reason for either rollback. Inspect every rule afterward and retain the historical delivery records for a separate disposition decision.

## Trigger controlled alert cycles

On each lab client, install `stress-ng` through its OS package manager. To raise CPU usage, run the following command in the client terminal. Wait for the 30-second recovery hold and a resolved event before starting a new CPU cycle.

```bash
stress-ng --cpu 0 --cpu-load 95 --timeout 150s --quiet
```

Use a dedicated lab volume of approximately 2 GiB and mount it at `/mnt/netratel-lab`. Begin with more than 60% free. The following steps require a distinct mount, calculate the allocation from its free space, and write a single file inside that mount. Run them in the lab client terminal.

```bash
lab_disk=/mnt/netratel-lab
mountpoint -q "$lab_disk" || exit 1
test ! -e "$lab_disk/incident-acceptance.fill" || exit 1
lab_bytes=$(df -B1 --output=size,avail "$lab_disk" | awk 'NR==2 { if ($2 > $1*0.6) printf "%.0f", $2 - $1*0.12 }')
test -n "$lab_bytes" || exit 1
fallocate -l "$lab_bytes" "$lab_disk/incident-acceptance.fill"
df -h "$lab_disk"
```

Leave the allocation in place until NetRatel records the breach. Allow at least two normal disk collections. After observing the admitted occurrence, remove the single file and wait for the configured recovery hold and resolved event. From the controller, capture each event ID, occurrence ID, admitted version, run ID, incident action ID and verified receipt. Check the organization and queue in RatelDesk using that tenant's independently authorized account. For a sensor case, use a lab HTTP health endpoint with a synthetic sensor expecting HTTP 200. Return HTTP 503 for enough consecutive scheduled polls to raise its alert, then restore 200 and verify its own receipt.

## Exercise drift and recovery

Use the same CPU and disk rules throughout. A controlled configuration or authorization denial is expected only for the designated test event. Give each row in the event ledger an expected outcome before raising the alert.

| Case | Procedure | Evidence required |
| --- | --- | --- |
| Draft lifecycle | Open and close the Flow, save an unchanged draft, move a node, save a mapped title change without publishing, then publish. | Reads and saves preserve the active version. Publication returns the new active version once. The next alert uses it with the same rule and execution identity. A pending occurrence still runs its original version. |
| Beta.34 migration | Restore a synthetic beta.34 database copy. Include an old version-only rule, a deliberate fixed pin, an ended occurrence and a verified receipt. Upgrade using the normal migration service. Review `flow_binding`, confirm `follow_active` with the returned revisions, and repeat the identical confirmation. | The original effective pin survives upgrade. Reviewed migration changes the binding once. Evaluation revisions, scopes, timings and receipts remain stable. A stale expected active version conflicts. Rollback is a reviewed binding edit that selects the original version ID. |
| Connector maintenance | Rename a connector. Refresh readiness. Rotate its credential using the approved pairing workflow with the same tenant, receiver, source namespace, grant and queue. Generate an event after each step. | The connector keeps its semantic revision and the Flow keeps its active version. Each eligible action has one committed receipt. The fresh credential can reconcile an original key. |
| Destination or grant change | Read `connector_impact` before changing a grant, disabling or retiring a connector. Use the reviewed connector revision to stage a replacement for each intended draft. Validate its queue and template. Publish the corrected Flow, then reread impact and the monitoring binding. | Semantic drift and revocation block writes. A different logical connector is selected explicitly. Prior evidence and uncertain deliveries remain available for disposition. The corrected route takes effect on future events after approval. |
| Receiver interruption | Stop the lab RatelDesk API before raising an alert. While it is down, observe pending or retry state. Restart it before the retry budget expires. Repeat with an approved lab proxy returning HTTP 429 with `Retry-After`, then HTTP 503, to the exact create/receipt path. Restore the proxy after the first retry is visible. | No operator resend. Each permitted event reaches one verified receipt with its original action identity. Temporary readiness retains the recorded last success. |
| Restart and ownership transfer | While a qualifying incident is pending, restart the accepting NetRatel API member or stop its container and let a second lab replica claim the work. Restart the RatelDesk API as a separate case. Disconnect and reconnect the telemetry client during another pending occurrence. | The successor continues from persisted state. The previous owner cannot write after its lease expires. The admitted occurrence preserves its original Flow version and action identity. A manual clear or revoked agent still blocks a first effect. |
| Response lost after commit | In the source-pair fault fixture, forward the original create request and wait for the committed receiver receipt. Drop the response after it commits. Restart the sender or receiver before reconciliation. Run the receiver's independent concurrent duplicate submission test as well. | One incident in the mapped queue. NetRatel observes the original receipt, and duplicate submission converges on that receipt. Previously successful actions keep their original receipt and attempt totals. |
| Exhausted delivery | Keep a lab receiver unavailable beyond the approved retry budget. Read the original action before and after an explicit recovery preview. | Terminal or uncertain status is visible. Review preserves the original binding, key, attempts and evidence. An uncertain create is reconciled using the original receiver scope. |
| Authority and tenant isolation | Revoke the saved execution credential and raise one alert. Try using the other tenant's connector on a draft. Reapprove only the original tenant's required grants, then raise a new alert. | The denied case stays denied, the foreign connector is rejected, and the newly approved event receives one incident in its intended organization. |

For container restart cases, run `docker compose ps --services` in the corresponding lab compose directory and identify the exact current lab service. Run `docker compose stop "$lab_api_service"` and `docker compose start "$lab_api_service"` there. Record which service and replica was interrupted, its restart time, and the lease and receipt observed on recovery. Keep an independent read of RatelDesk incident history for each organization.

## Run the 48–72-hour soak

1. Start the ledger in UTC before the first cycle. Every four hours, raise and resolve one CPU and one disk breach in each tenant. Run 12 cycles for 48 hours or 18 cycles for 72 hours. Record sensor and multi-action cases at the start and after the last restart.
2. Use the first cycle as a healthy baseline. Schedule publication after cycle 2, credential rotation after cycle 4, a short receiver outage after cycle 6, sender failover after cycle 8 and receiver restart after cycle 10. Run the designated denial, duplicate and retry-exhaustion cases separately and label each in the ledger. Keep unplanned interruptions and operator interventions visible.
3. Before and after each fault and at the end of each cycle, read `incident_delivery_health` for both tenants and sample `incident_delivery` for retrying or uncertain actions. Compare verified receipts with independently counted committed incidents. Retain sanitized application diagnostics and the immutable release acceptance receipt.
4. At the end, let eligible work settle within its configured budgets and reconcile every ledger entry. Gate the review on zero unexplained missing alerts, duplicate incidents or cross-tenant deliveries, and zero manual repairs for ordinary approved maintenance. A terminal failure, unknown outcome without disposition or lost receipt remains open. A green probe alone cannot satisfy the gate.

Use one ledger row per expected incident action. Record tenant, source type, event ID, occurrence ID, Flow version, run ID, action ID, expected disposition, observed organization and queue, key fingerprint, verified receipt, attempt count, pending age, recovery latency and manual interventions. Report totals for eligible events, admitted executions, expected actions, verified receipts, duplicates, retries, terminal failures, blocked routes, oldest pending age and manual interventions. Summarize deliberate denials separately from operational failures. Preserve the retained historical worklist and its dispositions.

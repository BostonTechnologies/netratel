# Monitoring incident delivery acceptance

Use an isolated NetRatel instance, an isolated RatelDesk instance and two synthetic tenants. Record both builds and deployment digests, PostgreSQL migration heads, replica identities and the start time. The isolated setup needs two enrolled Linux clients and a separate writable test filesystem on each client. Use two independent RatelDesk organizations, customers and named queues. Keep credentials in the lab's secret store and record only their approved identity references.

## Start with a release-candidate smoke

Run the actual source-pair smoke from the lab controller. Install the .NET SDK pinned by each checkout, Docker, Python 3, OpenSSL and Node.js 20 or later with npm. The source-pair runner installs its pinned Playwright and browser, exercises both products and writes a commit-bound acceptance receipt. It cleans up its own stack. Run the soak on a separate persistent lab using the approved release candidate and its normal compose files. [Source-pair acceptance runner](../../tools/testing/pairing/README.md) · [NetRatel install guide](../deployment/SELF_HOSTING.md)

```bash
export NETRATEL_PAIRING_SOURCE_ROOT=/srv/lab/source/netratel
export RATELDESK_PAIRING_SOURCE_ROOT=/srv/lab/source/rateldesk
export NETRATEL_PAIRING_RUNTIME_ROOT=/srv/lab/checks/pairing-candidate
export PAIRING_REQUIRE_CLEAN_SOURCE=1
bash "$NETRATEL_PAIRING_SOURCE_ROOT/tools/ci/run-pairing-acceptance.sh"
```

## Configure the two tenants

1. In each tenant, pair exactly one RatelDesk organization and customer. Enable incident creation. Approve one named queue and record its exact ID. In **System Connections**, verify the connection. Record `connector_readiness` and `connector_impact` for the connector.
2. Publish an alert-to-incident Flow using that connector and queue. Add a CPU rule scoped to the tenant's lab client with breach above 80%, recovery below 55%, 30-second holds and a 120-second freshness budget. Add a disk free percent rule for `/mnt/netratel-lab` with breach below 25%, recovery above 45%, 60-second holds and a 180-second freshness budget. Select **Follow active** for both rules. If disk filters exclude the lab volume, include only its exact mount and filesystem. Record each rule's evaluation revision, execution principal, Flow ID and active version from `flow_binding`.
3. Add one narrow tenant credential for management reads, and an approved identity for unattended execution. In a separate integration profile for each tenant, read its binding and connector readiness. Attempt the same reads for the other tenant with that profile and require access denial without returned resource data. Run `test_incident_connector` and compare persisted readiness before and after. Run confirmed `verify_incident_connector` at the reviewed revision with management authority and verify a new observation. Repeat with a read-only profile and require denial.
4. Configure notifications and any other Flow actions against lab-only destinations. For a multi-action test, use two independent incident actions and one notification or harmless script action with a unique lab marker. Record the expected set of action IDs for each event.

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

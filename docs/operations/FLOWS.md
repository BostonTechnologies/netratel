# Flows

Flows connect monitoring alerts and execution outcomes to typed decisions, investigation, permitted library scripts or jobs, and incidents or notifications. Automatic RatelDesk delivery requires an authorized connector with verified atomic idempotency. Discord and Slack use separately configured incoming webhooks; see [notification connectors](../integrations/NOTIFICATION-CONNECTORS.md).

## Configure and publish a flow

**New flow** opens a template library with search, category and AI requirements. Blank flow and every starter create disabled, unpublished drafts. Review the listed tenant prerequisites before publishing.

Node settings show configuration summaries and validation cues. Open **Manage** or **Select** to browse choices or edit collections. **Apply** commits the selection as one undoable edit. **Cancel** and Escape discard staged edits. The editor hosts these dialogs in fullscreen and restores focus to the launching control when available. Immutable versions support authorized inspection. A RatelDesk report preview uses synthetic data and a script-disabled report frame.

Use **Save draft** to keep edits in the draft. **Save and publish** saves the editor snapshot, validates the confirmed draft and publishes that exact revision. The status shows which immutable version is current, whether the draft has newer changes, and the execution enabled state. Open **View vN** to inspect the stored graph and resolved bindings. If a publication receipt or metadata refresh is interrupted, use **Refresh publication status** to reconcile it before another publication. Legacy versions may lack draft provenance. Publication preserves the execution enabled setting.

An unchanged save keeps the draft revision. Layout-only saves keep the active execution version. Publishing validates current destinations and the authority of enabled monitoring rules that follow this Flow. An equivalent execution graph returns the existing version. A changed approved graph becomes the active publication, and enabled follow-active rules use it on future occurrences. Existing occurrences and fixed pins retain their immutable versions. [Monitoring bindings and migration](MONITORING.md#review-an-existing-version-pin)


## Find and manage flows

The management table queries the selected authorized tenant on the server. Name search is trimmed, case insensitive and literal (including `%`, `_` and backslash), with a 128-character bound. Enabled and publication filters are independent: published means an immutable published version exists, regardless of enablement, later draft edits or run outcome. Sort by name, updated time or latest-run time; each order has a stable flow-ID tie-break. Latest run means run creation time descending, then run ID descending; flows without runs sort last in either direction.

Pages default to 20 with 20/50/100 options, a filtered total and first/previous/next/last navigation. Search, filter, sort, tenant and page-size changes restart at the first page. Refresh retains the query; writes reload authoritative results and an emptied final page is clamped. Query context is restored from the URL only after tenant authorization. Errors remain visible separately from no matches. The bounded row viewport keeps its header and actual pager visible. Named icon actions support keyboard focus and tooltips. The red/green enable toggle displays confirmed persisted state; pending or uncertain changes are reconciled before another write.

`GET /api/v1/tenants/{tenantId}/flows/summary` accepts `search`, `enabled` (`All`, `Enabled`, `Disabled`), `publication` (`All`, `Published`, `Unpublished`), `sort` (`Name`, `UpdatedAt`, `LatestRunAt`), `descending`, zero-based `pageIndex` and `pageSize` (1–100). It returns `items`, filtered `total`, `pageIndex` and `pageSize`. Authorization and filters precede count, ordering and paging. This metadata-only endpoint requires `flow.read`; it contains no draft, prompt body or execution pins. Opening drafts and immutable versions retains their existing content permissions. The original `/flows` endpoint and CLI/MCP list operations keep their full-content array contract and prompt-body restrictions.

## Delete a flow

**Delete flows** (`flow.delete`) is independently assignable from edit, publish and execute. The Web action uses its own capability. Review the selected name, tenant, UUID and revision; Cancel changes nothing. `DELETE /api/v1/tenants/{tenantId}/flows/{flowId}` accepts only the shared deletion intent `{ "expectedRevision": 4 }`. Tenant IDs and revisions must be positive and the UUID nonempty. Both graph generations use the same command without parsing their graphs. A delete-only caller receives only identity, authoritative revision, disposition, deletion time and safe conflict metadata.

Deletion locks the tenant and exact definition in the established transaction order, checks its revision and unfinished work, then disables and tombstones it together. The revision advances once, deletion actor/time, request correlation and audit are retained, and exactly one slot becomes available within the unchanged 128-active-flow quota. Rejected deletion does not disable or partly change the definition. A lost response can be reconciled by repeating the same authorized tenant/UUID/pre-delete revision: it returns `AlreadyDeleted` without another revision increment, audit or quota change. Other stale revisions conflict, and current authority is checked again on every repeat. Never substitute a newer revision automatically.

Queued, Running, RetryWaiting, WaitingForAi, AwaitingApproval and WaitingForExecution runs block deletion, as do live leases, current native execution/continuation obligations and automated AI turns. A conflict points authorized readers to history; it does not cancel, replay or erase work. If ingress admits work first, deletion conflicts. If deletion commits first, ingress cannot admit new processing; pending source/outbox intents settle under existing disabled/rejected semantics. Historical duplicate receipts remain readable and cannot restart effects.

Terminal `DeliveryUnknown`, including an unknown action within a terminal run, is retained history when there is no live lease, resumable local continuation, dispatch or automatic reconciliation obligation. Checkpoint JSON, accepted execution IDs and `MayHaveCommitted` evidence alone are not active work. Deletion preserves uncertain outcomes and replay keys; it neither proves nor reverses an external effect.

Deleted definitions disappear from active lists, counts, selectors and new admissions, and cannot be edited, published, enabled or cloned. Existing Monitoring references remain readable as unavailable/deleted targets and can be replaced or cleared. Authorized historical metadata (`/{flowId}/metadata`), version and run routes remain readable with a deleted-flow marker. Versions, actions, receiver evidence, audit and replay protections are not cascaded away. Ordinary terminal history keeps the existing 90-day retention clock; existing unknown-delivery protection remains. Deletion does not promise indefinite ordinary history or offer restore/purge.

## Create and configure a draft

Open **Signals → Flows** and choose an authorized tenant. New flow retains the alert template and blank schema-one draft choices. When the server supports schema-two drafts, choose a monitoring, sensor or execution template, give the flow a meaningful name, and configure its source, definitions, targets and destinations. Templates are disabled, unpublished drafts. Creation, editing, validation and preview perform no real actions. Publishing creates an immutable version; enabling admits matching future source transitions under that version's configuring authority.

The templates cover:

| Template | Configure before publication |
| --- | --- |
| Unified alert to incident | Review both branches, select a connection and support group for each incident, then choose a compatible report revision for each. |
| Infrastructure-only alert to incident | Configure the monitoring report and queue. Sensor alerts finish without delivery. |
| Sensor-only alert to incident | Configure the synthetic sensor report and queue. Infrastructure alerts finish without delivery. |
| Alert to incident | The existing alert mapping and RatelDesk destination; optional investigation remains available. |
| Job or request failure to incident | Execution scope, failure filter, supported investigation connection and RatelDesk destination. |
| Library script repair and linked rerun | Selected source scripts, a permitted pinned repair script and unresolved-incident destination. |
| Job success to follow-up script | Job scope, pinned follow-up script, explicit target/input choices and failure destination. |
| Job success to notification | Job scope and named notification destinations. |
| Request timeout and unknown outcome | Request scope and incident destination; distinct messages without automatic reruns. |

The server advertises draft editing and execution support separately. Publish explains when the selected schema is not executable. Unconfigured selections remain visible in a draft. Complete validation and publication reject missing required selections, inputs, outcome routes or connector references. Selected source definitions never silently become an all-tenant subscription. A clone is another disabled draft with independent node, edge and action identities.

## Route infrastructure and sensors in one Flow

1. In **New flow**, choose **Monitoring & sensors** and **Unified alert to incident**. The starter needs no AI connection. It uses the existing **Alert raised** trigger.
2. Inspect **Infrastructure monitoring?**. The typed condition compares `alert.source` with `Infrastructure`. The true path maps the infrastructure evidence. The false path runs only for a validated sensor event. A missing or contradictory source stops evaluation. The server checks the sensor, condition and polling location, including Server probes without an agent.
3. Open **Create infrastructure incident** and **Create sensor incident** separately. Select the same approved connector and vendor queue for both or choose independent destinations. Review and apply an exact compatible report revision on each action. An explicit standard presentation is also available when the receiver permits it. A new typed split requires a reviewed choice on each reachable incident action.
4. In **Preview sample**, test both **Infrastructure monitoring** and **Synthetic sensor · Server HTTP 503**. Check the traversed path, mapped text, connector, group and selected report. Use the report preview on the incident node to inspect a synthetic rendering. Preview never sends an incident.
5. Validate and publish the reviewed draft. Enable the version, then select it in the monitoring rule and the sensor alert condition. Check delivery health and the receipt after an authorized test occurrence. The [paired acceptance guide](monitoring-incident-acceptance.md) describes the disposable environment.

Use **Alert source** in a Condition with the text value `Infrastructure` or `Sensors`. Equality and inequality against those values establish which edges a source can reach. A condition on CPU, a name, a response code or other runtime data keeps both edges in scope for compatibility validation. The check includes RatelDesk actions in action groups. A deliberate **Finish** may skip delivery. Sensor fields are unavailable for infrastructure alerts. Bind `alert.sensorType`, `alert.sensorCondition`, `alert.sensorStatus`, `alert.sensorFailure`, `alert.sensorLocation`, `alert.sensorLatency` and the optional protocol measurements only where applicable.

The sensor wizard shows incompatible versions disabled with the offending report and revision. A previously selected pin retains its original name and version alongside the current active version. Changing the active version leaves that pin intact. Choose another version and save explicitly to move the binding. If the wizard returns to **Alerts**, resolve the displayed report, availability or authority error and retry without discarding other edits.

Upgrade all API and worker replicas before publishing the new typed source condition. Existing single-report graphs, generic v1 references and pending deliveries keep their immutable references. Before reverting a server to an older build, move new bindings explicitly to compatible historical versions and drain pending work on a version that understands the graph. Verify current authorization and receiver readiness after each change.

## Editor and viewer

The compact toolbar contains save, validation, preview and fullscreen controls. The searchable, collapsible palette leaves most space for the canvas; select a node to edit its configuration. Node headers identify their category and source or action, with useful definition, target and configuration summaries. Typed condition cards show their configured source, comparison and value; full settings remain in the inspector. Destination selectors configure actual integrations and credentials.

**Fullscreen workspace** fills the viewport in both editor and immutable viewer modes. The browser Fullscreen API is used where supported, with a full-window fallback. Dialogs, tooltips and popovers stay inside that root. Entering or leaving preserves the draft, selection, focus and pan/zoom. Escape cancels a connection or route gesture first and never discards the editor; use its explicit Close action.

Visible named ports are the connection controls. Drag an output to an input, or activate an output with keyboard/touch and then activate a compatible input. A dashed curved line appears before pointer release. Compatible targets highlight; invalid targets explain the rejection. Cancel clears the gesture without saving an edge. The same draft validation applies to every authoring path. Ghost and route previews stay in the browser without per-frame SignalR rendering; a completed gesture commits one layout or connection edit.

Select a saved curve to inspect or remove it; immutable viewers permit inspection without edits. In schema two, **Add route point** adds a saved bend; drag a point, adjust its coordinates, or use arrow keys (Shift moves by ten units). Tab leaves a handle normally. **Reset route** returns to automatic curves. Up to eight finite points within ±20,000 world units are saved per edge; selection, hover, ghost lines and playback are transient. Save/reload retains stable node/edge identities, routes, positions and viewport. Pan, zoom, fit, resize and the minimap use the native Velox surface.

**Undo graph edit** and **Redo graph edit** retain up to 32 local snapshots, coalescing a name edit or physical canvas gesture. Ctrl+Z, Ctrl+Shift+Z and Ctrl+Y use graph history when focus is outside an editable field; text fields retain their native undo behavior. Restoring an edit keeps the current pan/zoom and saved definition revision, and never saves, publishes or runs an action. Equivalent JSON object order and numeric spellings do not create a false schema-two edit or undo entry; captured null survives restoration. Incomplete unsafe intermediate forms are skipped on restoration. Reloading or changing tenant/flow starts a new local history.

Fit completes its native zoom and final positioning before a preview captures the viewport. Repeated Fit requests share the active operation. A failed or cancelled fit stays explicit; entering preview does not save the draft.

## Triggers, actions and branches

A graph has one trigger and an acyclic sequence of exclusive decisions. **Execution event** subscribes to job executions, library-script executions or requests. It is a different category from **Run job** and **Run library script**, which create work. Script events describe actual executions, not edits to a library definition.

Use the Job executions, Library script executions or Requests preset, then choose source families and genuine terminal outcomes. Scope the trigger to all matching executions in the authorized tenant or selected jobs/scripts. Searchable names retain their source family, so a job and a script with the same numeric ID are distinct. Agent and request-kind filters narrow supported sources. Request source-system values match exactly and case-sensitively; no selection matches every supported value. A native request may match its proven backing job definition while retaining the Request family. Library scripts produce Script execution events; select that family to filter their definitions. Unsupported stored filters remain visible until explicitly removed or their matching source is selected. Legacy fixed-target job actions retain their bound tenant/agent. New job actions retain their pinned target policy; only an explicit typed runtime binding may use a trusted source-event client.

Combined subscriptions may aggregate correlated job/request/script facts for the same accepted execution attempt and outcome. Each flow version and trigger is admitted independently. A known job-backed request or script step in an explicitly combined aggregate waits for its parent's complete terminal result, even when the Job source family is not selected; a request-only admission failure can trigger immediately without a job. Separate attempts or different outcomes remain distinct. Current enabled interval and event age are checked before choosing the deterministic bounded group.

**Run library script** chooses the source event's endpoint or an explicit fixed endpoint; a fixed selection is incomplete until an endpoint is chosen. Search results and retained selections show useful names and unavailable states. Discovery does not prove that a target is online or authorize a future execution. Missing parameter schemas are labelled unavailable rather than empty.

History shows up to 16 source-event references frozen at admission. A separate notice means additional eligible references were already known then; reaching 16 alone does not imply truncation. Later delivery receipts never rewrite this original source snapshot. Missing legacy references and references withheld by current source permission are labelled unavailable. Request target labels come from the same tenant's enrolled agent directory at the transition and retain those names after later edits.

| Outcome | Meaning and operator response |
| --- | --- |
| `succeeded` | A committed native terminal success. Request `Success` and `Completed` normalize to success while retaining the raw status. |
| `failed` | A definitive failure, including a completed script with an authoritative nonzero exit result. |
| `timed_out` | An authoritative deadline result; a mutable request label alone is insufficient. |
| `cancelled` | A committed cancellation. |
| `unknown` | Completion or delivery is unconfirmed. Preserve evidence and investigate; do not blindly rerun. |
| `unsupported` | Required replay material, execution support or enforced investigation capability is unavailable. |
| `denied` | Current source, execution, credential or target authority does not permit the action. |

Named outcome ports choose one next node. Conditions choose true or false; mappings produce a result. Alternatives may converge on one downstream node as an exclusive token, not a parallel join. Every declared outcome needs an explicit route in a published graph. Use **Finish** for an intentionally terminal branch. An independent notification action group retains each destination's stable identity and delivery receipt. Select an existing incident and choose **Add more actions** to keep its target while adding notifications. Each destination has its own durable outcome and receipt; partial success remains visible, and a safe retry resumes only destinations still needing delivery.

Typed inputs come from allowlisted event facts, earlier typed outputs or literals. Native parameters declared `secret_reference` (case-insensitive, with no whitespace trimming or aliases) accept a target-local reference name using `[A-Za-z_][A-Za-z0-9_]{0,127}`. Publication and dispatch check the actual pinned native parameter type; only the reference name reaches protected canonical admission, while secret values remain on the target. Checkpoints, trace snapshots and preview never expose that reference's value. Definitions retain their parameter names/types and required inputs. Missing data is unavailable; captured null, an empty string, zero and false remain distinct. A value from an earlier node must be available on every incoming path. Typed mapping aliases use `{input.name}`; the title/description token picker separates original event facts from AI findings. Additional investigation bindings add named event facts or guaranteed earlier outputs without replacing original evidence or authorizing a repair. Secret references are not rendered into incident templates or exposed as preview values. Arbitrary expressions, generated shell code, CLR types, SQL, graph-defined webhook URLs, cycles and hidden health checks are not execution inputs.

## Job targets and aggregate outcomes

Run job supports the same four [job target modes](JOBS.md) as manual execution.
For **Investigate low disk space**, save a RuntimeInput job with required
ClientId and map the alert's trusted `alert.agentId` to its target binding. A
real singular execution event can supply `event.target.agentId`. These are
allowlisted typed facts. ClientId(s), Hostname(s) and Tag(s) have separate
meanings; values are data, including punctuation. A fixed job cannot be
silently redirected by an event or script parameter. An aggregate-only event
does not supply an invented singular client.

In the schema-two action contract, `jobTarget` and `jobExecutionPolicy` are
server-pinned material. `targetBinding` contains the runtime target kind and an
ordinary typed input mapping. For ClientId from an alert, use
`{"kind":1,"value":{"source":1,"dataType":1,"path":"alert.agentId"},"allOf":false}`.
List bindings use data type Json (4) and an array. Prepared target bindings are
stored separately from script parameters in the durable checkpoint. Aggregate
event output includes `aggregate.targetCount`, `aggregate.targetPlanDigest`
and counts. Group/filter/runtime aggregate events leave `target.agentId` null.
Historical fixed-target schedule events retain the proven original singleton
AgentId and include `aggregate.legacyTargetAgentId`, preserving existing
AgentIds-filtered subscriptions. This bridge requires the protected original
fixed target, exact singleton frozen plan and persisted matching node; it does
not put a singular AgentId onto the parent run.

New published versions pin the definition/scripts, target policy, group ID,
runtime binding schema and execution policy. Group/filter membership is live
at each fresh action admission. An **HA Group** action chooses one healthy
authorized worker through the shared durable round-robin cursor; explicit
nodes, filters and runtime lists retain multi-node execution. Admission freezes its complete target set,
group revision, definition digest and target-plan digest. Duplicate delivery,
continuation and Rerun original execution use that original set and source,
including the chosen HA worker and its approved-pool proof, with current
authority checked before dispatch. The action's existing
whole-action timeout still applies while the aggregate runs.

The action observes one parent receipt bound to tenant, parent ID and both
digests. Its bounded output exposes aggregate counts and explicitly identified
node references; node logs keep native permissions and redaction. A parent
waits for its admitted children to settle and succeeds only when every
required node succeeds. Unknown physical outcomes remain Unknown rather than
being retried blindly. One canonical completion event belongs to the parent;
internal native children do not multiply existing job/script recovery flows.
Causation and recovery budgets are unchanged. Preview evaluates mappings and
synthetic results without admitting a job.

Old published fixed-target Flow versions retain their original protected
snapshot and target semantics. Public Requests also remain singular: a job
must resolve to exactly their protected TargetAgentId.

## Versions and existing alert flows

**Upgrade draft to named outcomes** changes an old draft locally until Save creates its next revision. Before Save, Undo can restore the prior draft schema; saved schema-two drafts cannot be downgraded. Existing schema-one drafts, published graph bytes/configuration hashes, connector revisions, receiver receipts and running continuations retain their original behavior. An old schema-one writer cannot downgrade and erase a newer draft. Published viewers and historical replay use immutable versions.

New schema-two configuration hashes sort JSON object members and normalize equivalent numeric spellings without converting through floating point. This preserves exact numeric strings and makes hashes stable when PostgreSQL stores JSONB. Schema-one serialization and published hashes keep their historical bytes.

Schema-one alert graphs retain their bounded single path: alert, optional condition, mapping, optional sequential investigation and a final incident/action group, or an AI-only final step. Their eight-node/seven-edge/32 KiB limits remain unchanged. Schema two permits repeated action kinds and bounded branches, with 32 nodes, 64 edges and 128 KiB canonical graph JSON. These authoring bounds do not raise execution, action-payload or trace budgets.

Alert mappings retain `{ruleName}`, `{clientName}`, `{resource}`, `{metric}`, `{severity}`, `{value}`, `{serviceState}`, `{occurredAt}`, `{offlineSummary}`, `{offlineCount}` and `{offlineClients}`. Offline alerts add their bounded outage summary even for older templates. Execution mappings use native values such as `{sourceKind}`, `{definitionName}`, `{definitionRevision}`, `{executionId}`, `{attemptId}`, `{targetName}`, `{outcome}`, `{rawStatus}`, `{reason}`, `{exitCode}` and `{executionLink}`. They never manufacture monitoring rule, metric or alert data.

Publication pins execution definitions, library revisions and content hashes, input schemas, job target policy and binding, execution settings and optional investigation guidance. RatelDesk incident actions publish a stable System Connection ID. Each new action captures the current approved configuration when it is admitted. A verified equivalent credential rotation preserves the approved receiver route and prepared payload. Create a new System Connection for a different incident destination, then review the dependent routes and their queues and reports before publishing. Review pending and uncertain deliveries before retiring the previous connection.

Legacy fixed-target versions retain their original target and digest. A script configured to use the source event target resolves and pins its actual target at canonical admission. Native definition names are retained exactly up to the 512-character flow metadata bound. An overlong name makes the definition unavailable for publication.

## Preview and historical playback

Preview setup opens in a dialog and does not push the canvas down. Select a synthetic monitoring or execution sample. To follow an external action's outcome, explicitly provide its sample outcome/output fixture. Without a fixture, the pure evaluator stops at that effect boundary and labels unavailable data. Conditions and mappings calculate real pure values; preview does not invent action success or AI findings.

A floating player offers play/pause, next/previous, restart, speed and exit. Selecting a node or captured step shows Input, Output, Outcome, chosen port, attempt and available timing/error data. Simulated, recorded, missing, captured empty/null and truncated values are labelled. Copy exports only the visible authorized bounded value or excerpt. Unvisited nodes have no captured output. Recorded node duration uses elapsed trusted time from its persisted start, including a durable wait; simulated duration is unavailable rather than invented.

Native action output comes from the committed execution's existing redacted detail projection. Missing, empty, withheld and truncated output remain explicit. A captured native reference stays available when an excerpt or total snapshot budget is exceeded; identifiers are exact strings throughout. **Open job run and logs** or **Open script execution and logs** opens the existing native viewer in a separate tab, preserving the flow workspace. That viewer checks current permissions and bounds its display: job logs to 2,000 lines and 262,144 output characters per step, script logs to 2,000 lines and output to 524,288 characters. Simulated samples and older traces without a captured native reference do not invent an execution link.

Historical replay reads the run's immutable graph and recorded snapshots, not the current draft. Older runs without snapshots say data unavailable. A changed draft or tenant/flow/version context removes stale traces and fences late responses. Recorded values are not replaced with edited preview samples.

Playback and backward stepping are presentation only. They perform zero script/job dispatches, AI turns, notifications or incident writes. Motion stays in the browser, respects reduced motion, pauses when hidden/offscreen and disposes timers/listeners when closed. It does not save the graph, dirty the draft or send per-frame SignalR updates.

## Authority and durable execution

The API checks `flow.read`, `flow.edit`, `flow.publish` and `flow.execute` for the selected tenant. Monitoring configuration requires both read and execute permission to select an active Flow or a fixed version. A route edit retains the saved execution principal and credential and checks whether they can use the new route. Transferring a rule's authority requires an explicit request using the configuring identity and records the change in audit. Source subscriptions and native execution selectors check their current source permissions.

Monitoring uses its pinned configuring principal and optional integration credential, retaining occurrence, suppression, bypass and fresh-evidence admission. Job/script/request sources use their own immutable transition and subscription evidence. RequestEventBus is a UI channel, not automation ingress. Native source state, transition fact and selected subscription intent commit durably together, including direct relational callback projections; a job event waits for its complete terminal result. Subscription creation, publication, enable changes and source selection share one tenant transaction order. The occurrence boundary uses trusted live database time after those locks; native Started/Completed timestamps remain separate. A delayed projection may therefore commit after enable even when its native completion was earlier. A later enable cannot resurrect an earlier committed transition or retarget an already selected version.

Before an unstarted effect, current principal/account status, tenant permission, credential scope/revocation/expiry, target validity, flow enablement and pinned revision are checked again. Native node executions keep their admitted target identities; a fresh aggregate job action resolves its pinned target policy once, then retains that complete plan through continuation. Already accepted work is observed through its canonical service; queue admission is pending, not success.

Runs persist node inputs/output references, decisions, selected outcomes, accepted execution IDs, attempt keys and continuations. Long jobs/scripts/investigations yield the worker and resume on the exact committed result. Routine polling does not spend another execution attempt. A graph's completed status means its selected path finished; recovery is verified only by the linked rerun's committed native success. Lease token, worker identity, increasing fence, expiry and checkpoint revision protect writes; a stale worker cannot overwrite a reclaimed run.

Canonical admission commits a stable action key and protected exact source/inputs/target before exposing work. A crash after acceptance but before the flow saves its receipt recovers the same native execution ID. Transport retries reuse their key; a deliberate rerun creates one new linked attempt.

| Durable evidence | Recovery behavior |
| --- | --- |
| No send started | A fresh authorized lease may proceed with the same pinned payload/key. |
| A successful receipt is committed | Finalize without sending again. |
| Send started, no receipt, no verified replay contract | Record Unknown/DeliveryUnknown; do not retry blindly. |
| Verified receiver replay contract | A permitted retry uses the same key and frozen semantic payload. |
| Proven safe transient rejection | Retry within the existing attempts/backoff/age budget. |
| Suppressed, revoked, disabled, unavailable or invalid dependency | Preserve the explicit failed/skipped/denied disposition. |

Incoming webhooks do not provide RatelDesk's verified replay contract. A rate-limit rejection may be safely retried; an ambiguous timeout after a send remains DeliveryUnknown. Exhaustion never overwrites verified success or ambiguous delivery evidence with a generic failure. Re-enabling a definition does not resurrect an old disabled event, and metric recovery does not automatically resolve a helpdesk ticket.

## Investigation, repair and verified recovery

Investigation receives the original failure, useful source/target/definition names, authorized bounded diagnostics and earlier outputs. Findings stay separate from original evidence. Execution-source investigations follow explicit named outcome ports; the legacy Stop/Continue-with-alert setting applies only to schema one. The incident may use `{aiSummary}`, `{aiEvidence}`, `{aiRecommendations}`, `{aiStatus}`, `{aiObservedAt}` and `{aiInvestigationId}`; mapping before investigation still receives final enrichment.

Automatic investigation requires an enforceable restricted tool capability. The current Netclaw protocol cannot express a per-turn restricted profile. When that restriction cannot be enforced, execution-source investigation returns explicit Unsupported/unavailable before sending a remote turn. A session name or prompt is not tool authorization. Existing approval requirements remain in force; an already authorized library action does not gain a new mandatory reviewer. Generated arbitrary code is not silently executable. The exact current failure code is `netclaw-investigation-tool-policy-unavailable`. See the [protocol evidence and integration boundary](../evidence/flows-investigation-policy-20261105.md) and [Netclaw integration](../integrations/netclaw-http-mcp.md).

Configure permitted pinned library/job repair actions and explicit targets in the graph. **Rerun original execution** uses a trusted replay descriptor for the original definition, inputs and target. Replayable job-backed requests use canonical job admission. Library-script executions use canonical script admission. A replayable child library-script step reruns that exact pinned step and target, never its whole parent job. Missing historical replay material, raw/unpinned steps and non-replayable requests return Unsupported. Unknown outcomes do not cause blind reruns.

The default recovery budget is one linked rerun, with a finite configured maximum of three and explicit causation to prevent recursive failure-trigger loops. Source ingress suppresses an action's event when the same flow appears in its trusted tenant-scoped ancestry, including a repair failure before any rerun. Other subscribed flows retain independent admission, with an eight-hop bound on causal chains. Repair-command success, accepted rerun IDs and AI text do not prove recovery. Only the linked rerun's authoritative terminal success reaches the recovered branch. An additional health check is an explicit graph action and condition.

An unresolved incident includes the original failure, source/target names, definition/run/attempt links, bounded diagnostic evidence, separately labelled findings, actual repair attempts and the verified rerun outcome or explicit uncertainty. Final enrichment is assembled before the first send; its semantic payload then stays frozen under the existing receiver key and receipt contract.

## Operational bounds and retest

Graph limits are independent of the 20-second worker execution slice, 60-second lease, five safe action attempts and 24-hour retry age. Operation deadlines are explicit and finite; yielding does not hold a worker for the operation's lifetime. Execution events are bounded to 16 KiB with exact string IDs and bounded diagnostic references. Detailed snapshots and excerpts have separate capture budgets; truncation is visible.

There are at most 128 definitions/tenant, 128 versions/definition, 256 active runs/tenant and 4,096 retained runs/tenant. History reads return at most 100 rows. Detailed terminal history is pruned after 90 days; ambiguous deliveries retain their keys and evidence. An original event older than the 24-hour ingress window cannot start another effect after pruning. Receiver deduplication retention must cover the supported retry window before safe replay can be enabled.

Use synthetic executions in a disposable tenant for acceptance:

1. Load an old alert flow and its immutable version; verify its original mappings and receipt.
2. Create a disabled template, configure named sources/definitions/targets/destinations, validate, then publish/enable deliberately.
3. Enter editor and viewer fullscreen; open preview/settings, connect/cancel ports, adjust a route at several zoom/pan positions and save/reload.
4. Preview a failed execution with explicit action fixtures. Step backward/restart and inspect missing/null/empty/truncated values; verify no real action occurred.
5. Run the configured failure path in the disposable environment. Verify permitted repair and one linked rerun by native IDs and actual terminal result; unresolved/Unknown/Unsupported/Denied/exhausted paths stay explicit.
6. Restart at acceptance and waiting boundaries, redeliver the same source event and confirm one native execution and one enriched incident. Inspect historical replay against the recorded version.
7. Check selected and all-tenant subscriptions, request-only rejection, correlated job/request aggregation, revoked authority and a representative graph near the v2 bounds.

## VeloxDev compatibility and notices

NetRatel pins the actual published `VeloxDev.Core` and `VeloxDev.Razor` packages to **10.0.1**. The published source metadata points to upstream commit `f2ac8a79de0448bcb29398a5ec77b13a5985b922`. Both packages supply the net8.0 assets selected by the .NET 10 InteractiveServer host with MudBlazor 9.11.0. Compatibility is checked by the assembled stage's normal build and focused runtime/editor tests; browser acceptance covers native gestures and geometry.

The adapter uses real native create/connect/move commands and waits for the matching completion event before replaying a following edge. Library command task completion alone does not guarantee model mutation has finished. Replacement canvases get unique instance IDs and keyed component lifetimes; callbacks and JS imports are fenced by cancellation and the selected tenant/flow generation. Captured geometry is canonical finite data. The backend adapter reconstructs only the reviewed node types, including the bounded action group, and uses the actual Core compiler/runtime; it never calls the library's arbitrary-type deserializer.

The native Razor CSS/JS assets are referenced under `_content/VeloxDev.Razor/` using the application's base path. The full upstream MIT copyright/permission notice is in [THIRD-PARTY-NOTICES.txt](../THIRD-PARTY-NOTICES.txt) and is copied into build/publish output.

Focused verification uses `NetRatel.Tests.Flows.*` for canonical validation, actual Core context isolation, API authorization/inertness/body limits and real PostgreSQL migrations/restarts/receipt/fencing/retention. PostgreSQL cases use the repository's standard Testcontainers fixture. Web component and Chromium tests exercise the actual editor, native connections and drag/layout/viewport save/reload, theme/zoom/mobile reflow and inert preview counters. Tests use deterministic receiver fixtures; they do not create tickets on a live helpdesk.

## RatelDesk internal incident presentation

The Web inspector and existing CLI/HTTP-MCP/stdio managed Flow schemas accept optional `incidentPresentation` on a `CreateIncident` node and a RatelDesk target within `ActionGroup`. Omission retains the legacy contract. Use the saved connector's authenticated `GET /api/v2/tenants/{tenantId}/connectors/rateldesk/{connectorId}/incident-templates` to obtain its standard reference and compatible published catalogue, then `POST` to the same path plus `/preview` with `{ "presentation": <exact reference>, "sourceKind": "job" }` for synthetic read-only preview. Never invent digests or select mutable latest during delivery. Publish validation checks source compatibility and the exact revision through that connector. No browse, preview, validation or dry-run creates an incident or execution.

For headless access use [authenticated template discovery and preview](../integrations/CLI_AND_MCP.md#alert-flow-starters-and-incident-report-discovery). Keep the complete returned immutable reference (`mode`, `templateId`, `revision`, `schemaVersion`, `contentDigest`, `layoutDigest`) in the graph. The headless graph uses the same server validators and preparation path as Web. The optional template scope is approved on the system connection, not by supplying a broader email credential. See [paired upgrade and activation](../integrations/rateldesk-pairing.md#automation-traceability-and-internal-reports).

## Route an incident to a support group

In RatelDesk, approve destination groups for the paired NetRatel source
namespace. The [pairing guide](../integrations/rateldesk-pairing.md#route-incidents-to-approved-support-groups)
covers the receiver requirements and approvals.

In NetRatel, choose the paired connector on **Create incident** or on each
RatelDesk action in an **Action group**. Open **Assign to support group /
queue**, search by name and select the approved destination. A single connector
can deliver different actions to different support groups. **Main Queue**
preserves the existing default. Use the clear icon to return to Main Queue.
Refresh the picker to check an existing selection after a group rename or grant
change. Results are capped at 50 in the editor. Refine the search to find more.

Upgrade every API replica before publishing a named route. Configure the
RatelDesk HTTPS Web origin so it can advertise the typed incident presentation.
Validate and dry-run the draft, then publish. These checks authenticate an
explicit destination through the paired connector. Update monitoring rules to
reference the intended published version. Execution-event flows pin their
connector and queue at publication as well. An unavailable or revoked group
causes an explicit delivery failure. Dispatch and recovery retain the intended
queue, receiver identity, request and idempotency key.

## Recover a failed incident delivery

Open **Failed incident deliveries** on the tenant Dashboard. The worklist
counts work at the action level, including failures in partially successful
runs and ended monitoring occurrences. Use the history filters for recovered,
discarded, pending, uncertain or automatically retrying deliveries. Use
**Review routes** for blocked monitoring rules and their proposed repairs.
The evidence chips show the last delivery, receipt and connector verification.
Open a row's details to review
the original failure, action and run references, and the resolution audit.
Current connector readiness and its verification time describe the saved
connection. The recorded revision describes the configuration used by the action.

Use **Probe current connector** to inspect the current tenant mapping and
authority without updating readiness. Use **System Connections** to persist a
verification. Make and publish any future flow correction separately. To recover
a historical delivery, select up to 20 rows and choose **Retry or reconcile**.
Review or edit the audit reason. Choose the original configuration or select a
current connection for the reviewed rows. Review the original and proposed
bindings, eligible rows and blocked reasons, then confirm. Refresh to see the
durable per-action results. Recovery resumes an interrupted lease, looks up a
possible receipt before resending, and reuses the original request and key
whenever any prior create could have committed. An expired resend window can
still permit receipt lookup within the receiver's verified retention period.
When the preview finds durable evidence that no request was dispatched, choose
**Review late first delivery** and confirm the new preview. The original action,
event and audit remain available in delivery history.

**Discard delivery** records a manual resolution and preserves the original
status and evidence. A discarded uncertain delivery still shows its
uncertainty in history. **Discard and clear alert** additionally requires a
current monitoring occurrence, `monitoring.clear`, and a corrected published
version bound to the active rule. It clears each eligible selected occurrence
once under the monitoring concurrency fences. If an earlier acceptance or a
potentially committed delivery makes re-arm unsafe, review the receipts and
operator audit. A cleared alert starts a new occurrence only after fresh
qualifying telemetry and its configured hold. See [Monitoring](MONITORING.md#evidence-and-episodes).

## Design an incident report

Choose **Create incident** or a RatelDesk action in an **Action group**. Select
the connector and queue, then choose **NetRatel custom report** under **Report
format**. Choose the alert source for this branch. The [connector guide](../integrations/RATELDESK-CONNECTOR.md#netratel-custom-reports)
covers receiver compatibility, pairing approvals and automation.

1. Choose **New report** to open the starter for that source. Name it and
   review the sample message and staff report. You can publish the starter
   directly. To reuse an existing report, choose **Select report** instead.
2. Choose **Customer message** or **Staff report**. The title is always visible
   to customers. Review the names and labels you use in the report and source
   configuration for that audience. Keep internal addresses and secrets out.
3. Choose a block to edit. Use the block buttons to add a heading, summary,
   status, paragraph, grid, table or divider. Drag a block or use **Move up**
   and **Move down**. The formatting buttons affect the selected text. Table
   cells can span one to four columns.
4. Select a text field or the title, search **Source data**, then choose a
   field or press Enter on it. You can also drag a field onto a block. The
   **Insert format** selector changes how the next compatible field displays.
   Use **Show when** to omit an optional section when a field has no value.
5. In a sensor report, **History** shows up to ten captured readings, newest
   first. Set the limit on the block. **Source link** adds a staff prompt
   when the occurrence has an authorized link. RatelDesk supplies the actual
   link through the separate staff source relations.
6. Choose **HTML** for the source and live preview together. Enter two opening
   braces or select a field to insert a binding at the cursor. Switching modes
   preserves the original source. Visual edits normalize spacing between
   blocks and XML quoting. Invalid markup stays editable in code. **Undo**
   and **Redo** apply to draft edits. **Use starter** restores the source
   starter as an undoable edit.
7. Compare multiple synthetic samples, light and dark previews, and plain text.
   **Validate** checks the draft with the server. **Save draft** persists it
   in the tenant library. **Publish** saves pending edits and creates an
   immutable revision. No preview, save or report publication sends a ticket.
8. Choose **Use revision** to stage the published report on this action. Check
   the queue and source, save and validate the Flow, then publish the Flow
   separately. Other actions keep their previous pins until explicitly edited.

Open **Manage library** to reopen a draft, inspect a published revision,
duplicate a report or review dependent Flows before retirement. Retiring a
report removes it from new selections. Existing published actions and prepared
deliveries retain their pinned revisions. A copy receives its own identity
when saved. With concurrent edits, duplicate local changes or reopen the draft
before attempting another save.

### Report fields and missing evidence

The source panel shows the available path, type, unit, audience and a synthetic
example for each field. Values at delivery come from the authorized alert
snapshot and the selected action. A sample illustrates formatting and cannot
establish that the source captured the corresponding measurement.

| Group | Evidence available to the customer | Additional staff evidence |
| --- | --- | --- |
| Alert | Rule or sensor name, source, severity, state, condition and captured expectation | Tenant, occurrence ID and authorized occurrence link prompt |
| Timing | Observed and raised times, first failure and last success when recorded, all in UTC | Same |
| Synthetic sensor | Protocol, availability, explanation, consecutive count, threshold and interval | Probe location and reason code |
| Measurements | HTTP status, DNS count, latency, TLS expiry and bounded reading history | Same |
| Infrastructure | Resource, metric, formatted or numeric value, recovery condition, free and total bytes | Monitored client |
| Mapping | None | Mapped priority when retained |

An absent optional field can hide its section. A missing unconditional value
displays **Unavailable** and generates a diagnostic. A missing reading history
omits the history table. A policy block or unavailable probe leaves availability
unconfirmed. A successful probe can still breach a latency threshold.

### Supported source markup

Version 1 uses XML-compatible fragments. Use `h2`, `h3`, `p`, `strong`, `em`,
`br`, `hr`, `table`, `thead`, `tbody`, `tr`, `th` and `td`. Close tags and escape
literal ampersands. Only `colspan` on cells, `data-if` for a presence check and
`data-history` on an empty sensor table are supported. Inserted values are
escaped as text. Scripts, raw links, CSS, external assets, arbitrary event
properties, raw output and credentials are unavailable.

```html
<h2>{{alert.ruleName}}</h2>
<p>{{alert.sensorReason}}</p>
<p data-if="alert.sensorLatency">Response took {{alert.sensorLatency|decimal}} ms.</p>
<table data-history="3" />
```

Each audience has a 16 KiB HTML limit, 12,000 text characters, 512 elements,
12 levels and 128 bindings. The rendered title limit is 256 characters. A
sensor report supports one history table per audience. Large dynamic values
can exceed a limit even when a synthetic example fits.

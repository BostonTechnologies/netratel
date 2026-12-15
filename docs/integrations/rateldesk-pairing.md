# Connect NetRatel and RatelDesk

Open **Account → Integration credentials → System connections** at
`/account/integration-credentials` in either product. API & MCP credentials
remain in their separate tab.

1. On either product, select **Generate a Pairing Code**. Copy the displayed
   code to the other product. It expires after five minutes, is single use,
   and a newly generated code immediately replaces the previous code.
2. On the other product, select **Create Connection**. Enter the peer's
   **Address** and **Pairing code**, then select **Pair & connect**. Supported
   addresses include DNS names and IP addresses with HTTP/HTTPS and a port.
   The exchange runs on the server and stays on this page.
3. After **Systems paired**, select the real **NetRatel tenant** and
   **RatelDesk organization**. Choose that organization's customer when
   enabling incident creation. Enter a connection name.
4. Select the independent capabilities you need: **Create incidents**
   (NetRatel → RatelDesk), **Run automation** (RatelDesk → NetRatel), or both.
   Automation is never enabled implicitly.
5. Select **Save** once. It validates the current permissions and selected
   resources, provisions the connector or automation binding, and activates
   the connection. **Connected** describes a saved and authorized mapping.

Pairing alone permits setup and authorized directory choices. It does not
permit incident creation or automation. Only existing authorized tenants,
organizations and customers are selectable; pairing creates none of them.
There is no consent page, second sign-in, approval checkbox, enable switch or
mandatory test. If Save fails, correct the actionable inline error and retry
the same form. Refresh reopens the existing unconfigured pairing.

## Recover a pairing

After a reload or disconnect, sign in as the same administrator, open
**System connections** and refresh **Pairing activity**. The server retains
the protected request for a ten-minute retry window. Never paste a code,
request body or key into a support ticket.

| What you see | What to do |
| --- | --- |
| Discovery failed before submission | Check the reported origin, DNS and trusted certificate. Retry the form while the code is valid. |
| Awaiting peer confirmation | Select **Resume pairing**. A missing response can mean the peer has already accepted the code. |
| Peer committed | Check local storage and the shared Data Protection key ring. Select **Resume pairing** to finish locally. |
| Pairing complete | Use **Continue setup** for an unmapped pair. Review existing mappings before adding another. |
| Rejected, expired or superseded | Check the connection list on both products. Generate a fresh code only if a new pairing is needed. |

The signed-in administrator can inspect recent outcomes at
`GET /api/v1/admin/system-connections/activity` and filter attempts by
`?operationId=<guid>`. The **Resume pairing** action calls
`POST /api/v1/admin/system-connections/operations/{operationId}/resume`
without a code. It rechecks authority and the original generation. An old
peer can replay its existing signed receipt without supporting these admin
routes. A peer with older diagnostics may give less detail.

After deletion, refresh activity to check the mapping or pair. Local
revocation is immediate. **Peer cleanup pending** means delivery is queued.
**Peer cleanup confirmed** requires the authenticated delete acknowledgement.
A rejected credential or lost reply leaves the outcome unconfirmed. If retries
run out, check the peer's list before taking further action. A replacement
generation supersedes old cleanup. The worker clears delivery secrets on a
terminal outcome and retains the outcome for seven days beyond the delivery
window. The UI shows up to 25 recent attempts and 25 recent cleanup records.

## Check each API replica

Use the normal trusted HTTPS ingress, including the deployment's existing
backend selection or affinity controls. From the signed-in administrator's
browser on each product, run the following in the developer console. Replace
the example with the other product's Web origin. Repeat for each API backend
in both directions. Keep the session on its own origin. The request invokes
only signed discovery from the serving API and never submits a pairing code.

```js
const response = await fetch('/api/v1/admin/system-connections/discovery-check', {
  method: 'POST',
  headers: {
    'Content-Type': 'application/json',
    'X-Requested-With': 'XMLHttpRequest',
    'X-NetRatel-Account-Request': '1'
  },
  body: JSON.stringify({ address: 'https://peer.example.test' })
})
console.table(await response.json())
```

Record each serving replica, operation ID and result. Compare the advertised
Web and API origins with the expected configuration. Require the same
installation ID and identity hash for every route to one product. The peer
checks fresh signed challenges on both origins using normal DNS, vetted
addresses and trusted TLS. Exercise **both** NetRatel ingress destinations
from RatelDesk. Match each operation ID in the destination's SystemPairing
logs to confirm which API handled discovery. If routing cannot reach every
replica, coverage is incomplete. Matching metadata alone cannot prove shared
state. Verify the database and shared key ring configuration as well.

For a failure, match the displayed reference to the server log. Compare
`Stage`, `Reason`, `Replica`, `ElapsedMs` and `OperationId`. Follow a peer
reference into the reverse discovery log if present. Correct DNS, routing,
the advertised origin or the trust chain on the failing path and record a
second check from the same replica. Keep normal certificate and address
validation enabled. The discovery sequence shares 16 seconds. The 23-second
exchange leaves time for reverse discovery and commit. The previous NetRatel
15-second exchange could expire before even one 20-second RatelDesk
discovery deadline. That timing alone cannot identify a past failed hop.

## Manage a connection

The list shows the connection name, peer address, mapped tenants, enabled
directions, status and last test result/time. **View** opens its configuration.
Each connection card shows its NetRatel tenant, RatelDesk organization, incident account, and capability directions. Use the toolbar to search, filter, or refresh the saved connections. The last-test panel shows a timestamp and diagnostic. A test becomes stale after 15 minutes or when the mapping needs setup again.

**Test connection** checks authenticated access, the current mapping and
selected capabilities without creating an incident or task. Testing is
optional after Save.

**Delete connection** removes the selected mapping and revokes its local
authority immediately, including when the peer is unavailable. Other mappings
between the same installations remain usable. Deleting the last mapping
also removes the pair credentials. An unused pairing can be deleted. Any
peer cleanup runs automatically; an offline peer has not acknowledged it.
Existing incidents, receipts, Flow runs and task history remain intact.

### Approve a saved execution account for a job

In NetRatel, open **System connections** and select **Paired Run as** on the
automation connection. Select the job and review its targets and effective
credential profiles. An operator with tenant administration, integration
management, job management, Run as and secret-use permissions for the mapped
tenant can select **Approve saved accounts**. The pairing and connection
owners must still have their retained authority for that mapping.

Approval applies to the current connection revision, reviewed job and the
displayed target and profile set. For a selector job, review requires a
resolvable target set. A changed mapping, definition, membership or profile
requires review again. **Revoke** removes that approval. An existing paired
installation can use this workflow on its current mapping. Refresh
**Execution readiness** on the RatelDesk binding after approval.

Jobs using the agent service account need no saved-account approval. An
inherited client default or an explicit job override needs approval when it
uses a saved profile. An HTTP 422 `run_as_denied` means NetRatel rejected the
attempt before creating an execution. If approval is required, revoked or
stale, review and approve the current scope. If connection authority is
unavailable, check the saved mapping, its owners' permissions and its
credentials before reviewing the job again. Search the RatelDesk attempt
reference in NetRatel operations to locate the matching rejection.

## Addresses and credentials

Valid HTTPS works with public or private DNS and reverse proxies. Deliberately
entered private HTTP hostnames or IPs use the same two-field form. Normal TLS
certificate and hostname verification remain enabled. The server checks DNS
destinations at connection time, blocks reserved and metadata destinations,
uses fixed protocol routes, refuses redirects and bounds request time and
response size. Separate Web/API origins are resolved through verified peer
metadata; there is no additional API-address input or private-HTTP switch.

Codes and credentials belong outside URLs, logs, notifications and browser
storage. Long-lived credentials stay protected on the server. The pairing
retains each administrator's setup authority and rechecks current permissions
when selecting resources, saving and using a business capability.

## Target-aware self-service automation

The planned pair for durable deadline/receipt reconciliation is RatelDesk
**0.1.3-beta.10** and NetRatel **0.1.5-beta.5**. Candidate release and paired
acceptance gates remain pending; use their verified public artifacts after
those gates complete. Existing catalogue, invocation and callback contracts
from the **0.1.3-beta.9 / 0.1.5-beta.4** pair remain supported.
Upgrade NetRatel first, complete its ordinary automatic database migrations and
replace older API replicas before admitting modern automation. Then upgrade
RatelDesk. Keep the current pairing, named tenant connections, primary
organization, protected credentials and persistent keys. This upgrade needs no
new credential, scope, manual policy/configuration change or re-pairing.

The additive migration introduced in NetRatel **0.1.5-beta.4** permits an absent
fixed agent and records the aggregate target-plan digest on managed bindings.
Existing fixed-agent bindings, in-flight intents, callbacks and history retain
their identities. NetRatel **0.1.5-beta.5** adds no schema migration; RatelDesk
applies its own normal upgrade migrations and continues to support SQLite and
PostgreSQL. Back up the databases and persistent keys through the normal upgrade
procedure.

For a saved connection with **Run automation**, open the request-service workflow,
select that exact connection and choose **Browse jobs**. Canonical fixed-agent,
explicit-node, HA group, selector and declared runtime-target jobs are projected
from the normal NetRatel Jobs catalogue. Target summaries, required inputs and
readiness describe definitions; online-worker eligibility is checked at invocation.
An empty catalogue can still be opened and refreshed. Bindings retain the exact
connection, canonical job ID, input mappings and runtime settings across reopening.

**Create job** offers current tenant nodes and enabled HA groups, a supported
command runner, executable content, execution policy and optional inputs. Choose
a runner installed on the workers. Failed creation retains the draft and shows
the structured operation/status/code/reference. Creation refreshes the same
connection and selects the resulting ordinary NetRatel job. Existing input-sync
operations preserve the job's identity and execution target.

HA admits one eligible worker. Explicit-node jobs retain their complete frozen
node set and native concurrency/failure policy. Each request-task attempt owns
one durable aggregate parent, persisted before child dispatch. Exact retries
observe that parent; changed payloads conflict and later attempts require a
verified terminal predecessor. Child success cannot complete the RatelDesk task.
Final callbacks bind aggregate terminal readiness and result hashes, include
bounded child summaries/results, and preserve acknowledgement, rejection and
explicit replay. Unknown physical outcomes stay unknown.

Contract 2 is selected by `X-NetRatel-Automation-Contract: 2` on catalogue requests.
Read-only capability and tenant target-choice endpoints use the existing paired
read grant; creation and invocation retain the paired invoke grant. Older
consumers continue receiving fixed-agent catalogue entries. A newer consumer
identifies an older peer through the missing capability endpoint and reports its
fixed-agent limitation; modern creation/execution requires the compatible pair.
A connection test proves current authentication/mapping and reports supported
contract capability without creating or executing a job.

After redeployment, verify both API/Web release identities. Keep the saved
connections, refresh the intended connection, bind the HA job, save/reopen and
submit. Verify one worker and final task status. Repeat for the five-node job,
checking the intended nodes and parent outcome. Create a job from real target and
content choices, independently find it in NetRatel, bind and run it, then inspect
correlation/run links and any structured errors. Hosted source/distribution
verification is separate from this owner deployment acceptance.

## Execution deadlines and outcome reads

### Execution reconciliation

The additive authenticated `GET /internal/executions/{orchestrationRequestId}/{orchestrationRunId}`
receipt accepts the original RatelDesk request, task and attempt identity in
`X-RatelDesk-Request-Id`, `X-RatelDesk-Task-Id` and `X-Correlation-Id` headers.
The read URL contains no query string. It matches the admitted service principal, tenant, saved mapping,
revision, peer identity and current authority. A receipt read never admits,
recovers, replays or resubmits work. Terminal status requires the existing durable
terminal-readiness/result-hash proof; otherwise the outcome remains unknown.

RatelDesk can use this receipt to reconcile a missed callback. Its own persisted
deadline remains authoritative for the local waiting period. An unavailable or
older provider cannot confirm termination: the task needs reconciliation and
must retain its attempt identifiers without automatically retrying. The normal
authenticated callback can reconcile that same attempt later. Existing pairing
and read/invoke grants remain unchanged.

The opt-in source-pair lane also drives the real rendered self-service form using
an ordinary unlinked local requester and the existing unlinked administrator in their original organization. It records
correlated success, controlled native failure, explicit on-behalf regression,
normal local requester ownership in My Requests, idempotent request retry and a dropped-callback/provider-read outage across a
RatelDesk restart. Faults exist only in the owned loopback transport fixture;
restoring the original terminal callback must recover the same task and parent.
Passing source/CI receipts and owner production testing remain distinct.

## Upgrade from the retired pre-pairing setup

Upgrade both products before pairing. Forward migrations retire previous
NetRatel ↔ RatelDesk setups, revoke their credentials and disable their old
connector/provider bindings. Pair afresh and save each desired mapping using
the steps above. Old permissions are not transferred to new connections.
No manual SQL cleanup, installation identity reset or cleanup wizard is needed.
Mixed-version use of the discarded protocol is unsupported.

Installation and Flow producer identities, signing keys, unrelated API/MCP
credentials, Netclaw connections and business history are preserved. Keep the
normal database and persistent-key backups when upgrading.

After installation, check pairing from either product, Save the intended
mapping, optionally Test, exercise each desired business capability, and
Delete a disposable connection. Published artifact integrity and source-pair
validation are separate from acceptance of your deployed installation.

## Automation traceability and internal reports

The coordinated feature requires **RatelDesk 0.1.3-beta.12** and **NetRatel 0.1.5-beta.6** or compatible later readers. These are candidate minimums until both public release publication records pass distribution verification. Existing v1 flows, keys, accepted receipts and prepared deliveries remain supported.

Upgrade the RatelDesk provider first, using its ordinary SQLite or PostgreSQL migrations and retained database/key backups. Then upgrade NetRatel and apply its PostgreSQL migrations. Keep the saved connection and its protected credentials. The existing admission, callback and receipt mechanisms retain their authority and IDs; business payload keys cannot provide origin context. Do not activate the new writer while older receiver replicas still serve traffic.

In RatelDesk, open **Administration → Templates → NetRatel** (`/admin/templates`). Choose an organization and clone an appropriate system default for jobs, requests, scripts and tasks, alerts or generic execution. Edit the customer-safe subject and internal body, preview synthetic data, save the draft and publish an immutable revision. Publishing expands and freezes the selected layout. Later draft/layout edits do not alter that revision. Retiring removes a template from new selection while retaining pinned history. The ticket subject uses permitted source, definition, outcome and target evidence. Restricted request identity, diagnostics, AI findings and recovery evidence go to the staff report.

On the saved system connection, explicitly enable **Browse and preview internal incident templates** when custom templates are required. Saving uses the existing current-authority approval path and grants only `rateldesk.incident-templates.read` for the mapped organization. Standard presentation uses existing incident/receipt authority. No email-administration credential goes to NetRatel.

In NetRatel, edit each intended **RatelDesk: Create incident** action, including individual targets in action groups. Enable **Use human summary and source relations** for the standard presentation, or enable **Use RatelDesk incident template** and select a published revision in the approved catalogue. Preview the title, primary message and staff report before validating and publishing the draft. RatelDesk selects the permitted content for the ticket, while the connector supplies priority, category and assignment.

### Review and upgrade monitoring and sensor templates

1. Upgrade RatelDesk first, then NetRatel. Open the draft for each active monitoring or sensor Flow and confirm the intended System Connection and destination queue.
2. For the built-in infrastructure monitoring or synthetic sensor report, select **Revision 2**. The editor offers this upgrade when revision 1 of the same template is selected. Preview an applicable disk, CPU, service or client availability sample, or choose the matching sensor protocol.
3. Save and validate the draft, then publish the reviewed version. Verify rules using **Follow active** resolve to the new version of the same Flow. Review any fixed version individually before changing its binding.
4. Raise one fresh, approved occurrence in an isolated tenant. Compare the list and detail title, Messages HTML and plain text, staff report and authorized link targets. Confirm the mapped organization and queue, the chosen revision and one verified receipt in the Flow run.

The upgrade applies to future admissions. Keep existing published versions and prepared deliveries for replay. Historical tickets retain their stored presentation and receipt.

A source dispatch snapshots the authoritative request, service/form/task, submitted-by and requested-for people and exact attempt before the first POST. The configured integration customer and machine actor remain separate; origin people do not become incident listeners. Missing legacy people are displayed as unavailable. Early incident delivery defers on the same key until retained admission/callback evidence proves the exact native execution. An unavailable origin fails explicitly; source-less monitoring/script events produce no invented origin relation.

Review the request task’s existing failure policy when adding an incident flow. `BlockRequest` and `FailRequest` retain their separate RatelDesk confirmed-failure escalation, so those policies can produce an additional incident alongside the configured NetRatel action. The paired traceability fixture uses `Continue` for its additional task to isolate one incident per action; its original task and native execution still fail. This feature does not change those request policies.

The incident shows its primary message under **Messages**. Staff can expand **Staff automation report and source links** beside it, or open the **Automation** tab. Viewing a report from a request also requires access to the affected incident. When a report includes a restricted source request, viewing it requires access to that request. Reports include permitted measurements, navigation, execution targets and diagnostics. The safe primary message reaches ordinary ticket readers, notifications, search and public or portal projections.

Neutral **Link ticket** is available in incident, request and change Relations tabs, with scoped type/reference/title search and reciprocal links. It changes no state, SLA, assignment, listener or notification. **Duplicate of** and **Close / Link** remain explicit incident operations. Both ends must be visible and manageable; counts and choices are permission-filtered before paging.

NetRatel indexes only trusted admitted source references and verified committed incident receipts. Search `REQ-DEMO-001` or `INC-DEMO-001` through the top bar, full results or Requests filter. Matches are exact-first, case-insensitive bounded prefixes, scoped to tenant/peer/organization. Request, job execution and flow run are distinct results. Related resources show safe source people/context and implemented request/job/flow routes. IDs such as `639300000000000001` remain decimal strings on JSON boundaries.

The existing local outbox projects associations in bounded transactions. Projection recovery never dispatches an incident. A resumable cursor scans retained bindings (100 per batch), then verified receipt sidecars (50 per batch); pending projections use batches of 32. An unprovable legacy origin is unavailable, not reconstructed from arbitrary payload/log text. The checkpoint records unavailable admission/receipt evidence. Backfill neither runs jobs/flows nor modifies remote tickets or historical source evidence.

For owner retesting after distribution verification: publish/select an internal template, submit a successful isolated request and confirm normal fulfillment, then submit a deliberately failing isolated multi-node directory check. Inspect the safe subject, **5 of 5 targets failed**, actual later activity/exit code, report and reciprocal request relation. Search both tracking references, open the exact job execution and flow, and confirm that source failure and successful incident delivery remain separate. Retry/restart the delivery without another incident, report or relation. Production deployment and owner acceptance remain separate from automated and distribution checks.

See the mirrored [v2 contract](../contracts/rateldesk-incident-create.v2.md) for exact bounds and fingerprint semantics.

## Route incidents to approved support groups

The browser approval editor requires RatelDesk v0.1.4-beta.14 or a compatible
later release. In RatelDesk, sign in as an instance administrator and open
**Administration → Integrations → System Connections**. Find the saved
NetRatel mapping with **Create incidents** enabled. Under **Approved incident
queues**, choose **Manage queue routing**, select up to 100 eligible groups
and choose **Save approvals**. A group must serve the mapped organization
through ownership or enabled provider coverage.

In NetRatel, open the [Flow action](../operations/FLOWS.md#route-an-incident-to-a-support-group)
and select **Assign to support group / queue**. If there are no eligible
approvals, **Manage approved queues in RatelDesk** opens that mapping's
editor on the paired RatelDesk Web origin. After saving approvals, use
**Refresh support groups** in the picker. Choose a group, save the draft,
validate it and publish it. Each standalone or grouped action can choose its
own destination on the same connector. Main Queue remains the choice when
the action has no named group.

**Test connection** under System Connections checks named queue discovery
alongside ordinary incident readiness. Adding, revoking or restoring a group
approval takes effect on refresh without pairing again. A new mapping needs
its own approvals. A revoked or ineligible named group is rejected. Flow
history shows the intended queue and the queue verified in the receiver's
[acceptance receipt](../contracts/rateldesk-incident-create.v3.md).

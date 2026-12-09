# API reference

NetRatel serves its generated OpenAPI document at `/api/openapi/v1.json` and
its Scalar reference UI at `/api/docs/`. Both routes are anonymous so an
operator can inspect the contract before signing in; calling a protected
operation remains subject to the API's normal authorization boundary.

The Web application serves the UI and proxies the document on the same origin.
Use the server selected in Scalar as the base URL and keep each operation's
version prefix in its path. The `v1` document describes the published API,
including `/api/v2` routes. Call `GET /api/v1/system/version` for the installed
product build.

## Navigate the reference

Expand a functional group and then a child tag. Each operation appears under one
tag. Use search to find an operation by its summary or path. Scalar lists schemas
under **Models** and offers a JSON download from the introduction.

| Functional group | Includes |
| --- | --- |
| Getting Started | Setup status and installed product version |
| Identity & Access | Sign-in, accounts, roles, integration credentials and device pairing |
| Tenants & Configuration | Tenant settings, instance configuration and branding |
| Secrets & Execution Credentials | Secrets, vault connections and tenant execution accounts |
| Clients & Fleet | Client records, enrollment, installs, services, updates, inventory and offboarding |
| Automation & Execution | Jobs and runs, execution groups, tasks, requests, scripts and Flows |
| Remote Operations | Commands, terminals, files, remote support and computer use |
| Monitoring & Telemetry | Monitoring, alerts, historical metrics, Client data and dashboard |
| Integrations & Notifications | RatelDesk, system pairing, external orchestration, notifications and delivery |
| AI Assistant | Netclaw, investigations, prompts and AI-agent diagnostics |
| MCP & Operator Tools | Delegation, policy administration, operator v2 tools and managed application operations |
| Reporting & Search | Global search and related automation resources |
| System & Diagnostics | Health probes and signing diagnostics |

The document preserves the operation IDs. Scalar links to operations can include
the child tag slug. If an old link no longer opens the operation, search for its
method and path and copy the current link. Clients generated with a tag-based
grouping option may generate different classes or modules.

## Authentication and scope

The authentication alternatives shown on each operation describe the credentials
it accepts. Local sign-in uses a browser session. When using **Try it** on the same
origin, authenticate first. Supply `X-NetRatel-Account-Request` with value `1` for
local-session writes that require the account-request CSRF check. OIDC uses a
bearer access token, and Hybrid enables both sign-in methods. Use a scoped API
integration credential where the operation lists that alternative.

Native Clients, machine callers and paired services have separate credential
boundaries. A v1 pairing setup call requires the applicable peer proof. A paired
business operation checks the current saved connection and scopes. HTTP MCP
ingress credentials are purpose-bound. Operator routes also check the delegated
caller, requested operation and target where applicable. Keep deployment
credentials in approved client storage.

Provide tenant and resource IDs allowed by your current grants. Use the paging
convention described on each operation. Repeat cursor queries with the same
filters and sort. Check the HTTP status and use the response's error code or
correlation reference when supplied.

## Request history

In **Automation & Execution → Requests**, use \`GET /api/v1/requests/history\` for an authorized page of Request summaries. Pages are one-based and default to 20 rows. Select 20, 50 or 100 using \`pageSize\`. Use \`search\`, \`status\` and optional \`tenantId\` to refine the query. The response includes the matching total and global status counts for the same authorized scope. Results sort by update time and then ID, both descending.

Use \`GET /api/v1/requests/{id}\` for protected inputs and detailed diagnostics. Existing integrations can continue to use the array returned by \`GET /api/v1/requests\`.

## Maintain the catalog

[NetRatelOpenApiCatalog](../../src/NetRatel/NetRatel.API/OpenApi/NetRatelOpenApiCatalog.cs)
owns the groups, child tags and order used by the generated document and Scalar.
Choose an existing tag when registering a new documented operation. Attach one
`WithApiDocumentation` call to the operation, alongside its authorization and
response metadata. The established version endpoint uses this pattern.

```csharp
group.MapGet("/version", ReadVersion)
    .AllowAnonymous()
    .WithApiDocumentation(
        NetRatelOpenApiCatalog.Tag.VersionAndCapabilities,
        "Read the installed product version",
        "Returns the API build's release version and available source and build provenance.");
```

For an existing route already assigned in a catalog file, update its entry or
move the assignment to endpoint metadata in the same change. If a new domain needs
a tag, add its descriptor under the appropriate group, give it a short description,
and update the generated-document expectations. Add specific constraints, paging
or lifecycle details where the handler supports them. Use synthetic examples.

Run the focused tests from the repository root with the pinned SDK and Docker
available to the API test fixture.

```bash
dotnet test --project src/NetRatel/NetRatel.API.IntegrationTests/NetRatel.API.IntegrationTests.csproj \
  -c Release --filter-class NetRatelOpenApiTaxonomyTests ReleaseOpenApiDocumentTests
tools/ci/validate-layout.sh
```

Open `/api/docs/` through the Web gateway when changing the taxonomy or UI. Check
the sidebar, search, operation links and a supported test request. See
[CLI and stdio MCP](../integrations/CLI_AND_MCP.md) and
[HTTP MCP setup](../mcp-http/setup.md) for runnable integration guidance.

## Client install link contract

`POST /api/v1/client-install-links` creates an idempotent, protected grant for
an existing verified local client artifact. Its JSON request names `tenantId`,
`runtimeId`, optional `artifactVersion`, `validForMinutes`, `maxUses`,
`installAsService`, `silentInstall`, and a caller-generated GUID
`idempotencyKey`. The JSON result includes the management `id`, selected
version and SHA256, expiry, remaining uses, public URL, install command, and
script preview. Repeating the same key and inputs returns the same grant;
changing inputs with that key is rejected. The route requires the
`ClientArtifactsWrite` operator policy.

`GET /api/v1/client-install-links` lists recent grant metadata, optionally
filtered by `tenantId`; `GET /api/v1/client-install-links/{id}` reads metadata;
and `POST /api/v1/client-install-links/{id}/revoke` revokes a grant and its
underlying enrollment code. These routes have the same operator policy.
Management responses should be handled as sensitive because creation returns
the protected script and capability URL.

Anonymous `GET` and `HEAD` on `/clients/install/{token}.sh` or `.ps1` return
raw script content only while the grant is active. Invalid, expired, revoked,
exhausted, extension-mismatched, and query-overridden requests fail. Fetches
do not consume enrollment uses. Clients should treat the URL as a bearer
capability and must not log it. The prior client-script file-response route
retains its existing response type for compatibility.

## Flows

`GET /api/v1/tenants/{tenantId}/flows/schema-capabilities` separates
`supportedDraftSchemas` from `executableSchemas`. Authoring and explicit draft upgrades
use the former; publication requires the latter and complete current dependency checks.
Schema-one drafts, immutable graph/configuration hashes, enum values and continuations retain
their historical path. An older writer cannot downgrade a stored newer draft.
Managed MCP Flows operations retain their schema-one input/export contract; their graphless
mutation routes cannot alter a schema-two definition.

Schema two retains `FlowGraphDto` with nullable-omitted additions. Its new kinds are execution
event (7), run library script (8), run job (9), rerun original execution (10) and finish (11).
The shared catalogue defines stable named ports independently of displayed labels. Each outcome
has at most one outgoing edge; alternatives converge as one exclusive token. Publication requires
all declared outcome routes, an acyclic reachable graph and valid typed inputs. Earlier outputs
must be available on every incoming path. General joins, cycles and arbitrary executable expressions
are not accepted.

The graph budget is 32 nodes, 64 edges and 128 KiB canonical JSON, including at most 32 input
bindings/node and eight finite world-coordinate route points/edge. Schema one's eight-node,
seven-edge and 32 KiB limits remain unchanged. Stable edge `id` and optional `route.points` persist;
hover, selection, live connection geometry and playback do not. Explicit migration keeps node IDs,
assigns edge IDs and exposes missing new outcome routes without rewriting published history.
Canonical cloning remaps graph-owned node/edge/action identities and bindings into a disabled draft.
For schema two, `FlowGraphSerialization` sorts JSON object members and normalizes exact numeric
spellings before size/hash calculation, so PostgreSQL JSONB round trips preserve the configuration
hash. Schema-one bytes and hashes retain their historical serialization; published versions are not rewritten.

Execution facts use `FlowExecutionEventDto` schema one with exact source, normalized and raw outcome,
definition/execution/attempt identity, target, timestamps, causation and bounded evidence references.
Execution identifiers remain strings across JavaScript; numeric IDs use decimal text without number conversion. The native fact budget is 16 KiB; the
source-aware runtime wrapper is 24 KiB. These limits are separate from the graph, prepared-action
and trace budgets. `occurredAtUtc` records the source transition/terminal-ready selection boundary under the durable
subscription locks and live database clock. Native `startedAtUtc`/`completedAtUtc` remain separate: a delayed
projection can commit after enable even when native completion was earlier.
Replay descriptors reference server-owned protected original inputs/definition/target;
they contain no credentials and confer no authority. The immutable run envelope retains up to 16
contributing source-event IDs and an omitted-default `sourceEventIdsTruncated` flag for additional
references known at admission. Later delivery receipts do not rewrite this flag or snapshot.
Run-detail reads require current source authority before exposing either; historical absent references
and withheld references remain unavailable rather than becoming an invented empty list.

`GET /api/v1/flows/tenants` returns authorized tenant names and effective flow permissions.
All routes below are under `/api/v1/tenants/{tenantId}/flows`; current tenant permission is
checked before definition/version/run disclosure.

| Route | Permission and behavior |
| --- | --- |
| `GET /`, `/template`, `/{flowId}` | `flow.read`; bounded definitions and the historical alert template. |
| `GET /schema-capabilities`, `/templates` | `flow.read`; explicit supported/executable schemas and named disabled configurable templates. |
| `GET /connectors`, `/execution-connectors?sources=Job&sources=Request` | `flow.read`; current authorized destination references. Source-aware lookup uses the selected native source permissions. |
| `GET /execution-definitions?sourceKind=Job&search=inventory&afterId=42&limit=50` | `flow.read`, `flow.execute` and native job/script permission; searchable metadata with decimal-string cursor and at most 50 results. |
| `GET /execution-definitions/{sourceKind}/{definitionId}` | The same source permissions; current revision/hash/input metadata and bound target, with unavailable references explicit. |
| `GET /execution-definitions/targets?sourceKind=Script&search=synthetic&afterId={agentId}&limit=50` | The same source permissions; eligible named target metadata and GUID cursor. Discovery does not promise online presence or future execution authority. |
| `GET /execution-definitions/targets/selected?sourceKind=Script&ids={agentId}` | Bounded retained target selections; repeat `ids` for at most 128 entries. |
| `POST /validate`, `/dry-run`, `/dry-run-execution` | `flow.read`; complete validation and deterministic inert evaluation. V2 preview supplies exactly one source plus optional explicit external outcome/output fixtures. |
| `POST /`, `POST /from-template` | `flow.edit`; new inert draft. Template creation uses a separate request with template key and name, and returns disabled/unpublished revision one. |
| `PUT /{flowId}/draft`, `POST /{flowId}/clone`, `PUT /{flowId}/enabled` | `flow.edit`; canonical revision-fenced mutation. Existing definitions require `expectedRevision`. |
| `POST /{flowId}/publish` | `flow.publish`; immutable version after current execution pin, connector authority/capability/revision and graph checks. |
| `GET /{flowId}/versions`, `/{flowId}/runs`, `/{flowId}/runs/{runId}` | `flow.read`; bounded paired-tenant history. |
| `GET /versions/{versionId}`, `/runs/{runId}` | `flow.read`; direct paired lookup for deep links. Source/AI/output permission checks redact unavailable data explicitly. |

Successful mutations return `FlowDefinitionDto`; publish returns `FlowVersionDto`. Rejections
use bounded safe codes: 409 for revision conflict, 429 for capacity and 422 for unavailable/unauthorized
dependencies. An unverified receiver returns `receiver-idempotency-unverified` and preserves the draft.
Definition/target query denials return 403; unsupported lookup families return 422 and malformed filters 400.
Native Request events currently prove Job backing only; library executions emit Script events.
Publication returns 400/`execution-trigger-source-unavailable` when active selected Script references
lack the Script source family. Generic pure simulation remains separate from native producer capability;
legacy single-family definition IDs retain their stored meaning.
Execution definition metadata retains names up to 512 characters; exceeding that bound is explicit.
Pinned native `secret_reference` inputs accept only an environment-name reference matching
`[A-Za-z_][A-Za-z0-9_]{0,127}`. The reference name is passed only into protected canonical admission,
never resolved or rendered by preview, and is excluded from durable node input snapshots.

Schema-two save/validate clients send `X-NetRatel-Flow-Schema: 2` to select the finite graph body
budget before JSON binding; ordinary schema-one limits remain intact. The separate v2 preview body
budget includes bounded source and fixtures. Declared and chunked bodies follow the same limits.
Missing fixture output is unavailable; explicit JSON null and empty values stay distinct.
Recorded node timing uses the persisted start and trusted elapsed time across durable waits;
simulated timing remains null. Native output uses the existing authorized redacted projection,
with explicit missing, empty, withheld and truncated labels and exact string execution references. Preview
performs zero script/job admissions, AI turns, notifications and incident writes.

Actual node traces may include null-omitted `executionReference` metadata outside their bounded input/output
snapshots. It contains Job or Script `sourceKind`, exact string `executionId` and `definitionId` (omitted for
legacy Script identities without a known library definition). Job definition/run IDs are canonical positive
Int64 decimal strings. The trusted native trigger or accepted canonical receipt supplies the reference;
truncating a snapshot does not remove it. It grants no read authority: the separate native execution viewer
checks current JobManagement/ScriptExecute permissions and bounds its log/output display. Simulated
traces do not create native references; omitted historical references remain unavailable.

There is no browser/API execute route. Durable native transitions commit immutable source facts and
selected subscription intents; the trusted backend ingress consumes their exact IDs and rechecks
current source authority. Combined subscriptions aggregate only the configured version/trigger,
accepted attempt and outcome, retaining contributing facts. A proven job-backed request or script
step in an explicit combined aggregate waits for its parent terminal-ready result, even when Job is
not selected as a source. Request-only failures do not need a job.
Unknown/DeliveryUnknown is distinct from definitive failure or authoritative timeout.
See [Flows](../operations/FLOWS.md) for durable admission, replay, recovery and receiver behavior.

## Release verification

The fast PR and main workflows run the generated-document and Web-proxy
regressions. The existing optional browser and Compose checks cover deployment
journeys. For runnable deployment and
credential examples, use [first-run setup](../deployment/FIRST_RUN_SETUP.md),
[configuration](../deployment/CONFIGURATION.md), [self-hosting](../deployment/SELF_HOSTING.md), and
[CLI and MCP](../integrations/CLI_AND_MCP.md).

## Reviewed MCP expiry

Reviewed access proposals and approvals accept exact UTC instants with at most
six fractional digits, matching PostgreSQL microsecond storage. Unsupported
precision is rejected before date parsing or persistence; an accepted expiry is
never rounded. The 30-day preset adds 720 hours to the displayed UTC reference.
See [reviewed setup](../mcp-http/setup.md) for protected delivery and lifecycle.

## Job input confidentiality

The server binds each submitted run to an immutable parameter sensitivity
snapshot and definition revision. Web parameters of type `secret` are masked
as `[REDACTED]` in both `inputsJson` and derived options. Ordinary values keep
their JSON types and original keys, including empty strings, Unicode, zero,
and false. MCP `secret_reference` parameters keep their opaque target-local
references; inline secret defaults remain rejected by the MCP contract.

Run detail/list/query responses, stream snapshots, linked task history,
step output, MCP job logs and linked request diagnostics use the same server
projection. The raw input is never sent to the browser for cosmetic masking.
There is no reveal API. Job-management access does not grant access to the
protected execution payload. Secret input values echoed verbatim in run
errors, task results, command labels and logs are also scrubbed before their
ordinary projections are persisted. Scripts must still avoid printing
transformed or encoded credentials; input redaction cannot infer arbitrary
transformations performed by user code.

Run responses include `inputProtectionStatus` and
`submittedDefinitionRevision`. `submitted-definition-v1` means sensitivity
was captured from the authoritative submitted definition. Editing parameters
or deleting the source definition cannot downgrade a retained run's snapshot.
Historical rows without a complete submission snapshot use
`legacy-unknown-v1`, with no fabricated revision. The first server read or
recovery protects the exact historical execution material and masks every
input/option and free-form diagnostic conservatively. This inspection does
not execute the job. Existing accepted terminal callback hashes are rebound
to the protected projection only after the original body matches its
committed hash; an existing mismatch remains rejected. Backups made before this upgrade can still contain
historical plaintext and need the deployment's normal protected backup
retention treatment.

Exact input and execution options are stored separately under the API's
Data Protection key ring, bound to the tenant, job and run (or linked request)
identity. Only internal execution, recovery and diagnostic redaction can access this
material; ordinary responses never include it. Restore the
original durable key ring alongside the database; missing keys fail recovery
with a value-free error. The migration refuses destructive downgrade once
protected payloads exist. See [self-hosting](../deployment/SELF_HOSTING.md)
for durable storage and backup requirements.

## Recurring job schedules

Job definitions return a canonical cron expression, named time zone, server-owned
revision and activation state, next due UTC instant, and previous occurrence.
Schedule validation and preview use `POST /api/v1/jobs/schedule/preview`.
The existing definition write operations accept the same schedule input. A
standalone schedule update uses `PUT /api/v1/jobs/{id}/schedule` and activation
uses `POST /api/v1/jobs/{id}/schedule/activate`. The tenant-filtered outcome
ledger is available at `GET /api/v1/jobs/{id}/schedule/occurrences`.
See [recurring schedules](../operations/JOBS.md#recurring-schedules) for
request examples and upgrade behavior.

### Client artifact retention

Under `/api/v1/client-updates/local-releases`, `GET /retention` previews current policy and eligible versions. `POST /retention/apply` takes `{ "confirmed": true, "inventoryTokens": { "<version>": "<preview token>" } }` and returns per-version receipts and reclaimed bytes. `GET /{version}/{rid}/archive` streams the exact archive under a transfer lease. `GET /api/v1/client-artifacts/imports/{id}/verify` checks imported checksums and manifests. These routes require the instance `artifact.publish` permission. See the [MCP and CLI lifecycle guide](../mcp-http/client-release-artifacts.md).

### Tenant job retention

The Job Runs group includes `GET` and `PUT /api/v2/tenants/{tenantId}/jobs/retention/settings`, `GET .../status` and `POST .../preview`. Require `tenant.admin` on the exact tenant. Preview accepts optional proposed periods and changes no execution records. A save requires the observed `expectedRevision` and an audit reason. Revision and maintenance conflicts return 409.

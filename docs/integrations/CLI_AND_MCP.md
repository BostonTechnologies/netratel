# CLI and MCP

The CLI, stdio MCP server, and HTTP MCP service are separate product
interfaces. They use the API's authorization boundaries and should receive
least-privilege credentials appropriate to their caller.

The stdio MCP server is intended for a local MCP host process. HTTP MCP is an
optional separately deployed service; it is not required for normal Web/API or
native Client operation. Configure its explicit authentication mode, canonical resource, allowed operations and network policy before exposing HTTP MCP. See the [HTTP MCP operator guide](../mcp-http/README.md) and [Web/YARP single-origin routing](../deployment/web-gateway.md).

HTTP MCP requires HTTPS OIDC discovery metadata by default. The
`NetRatel:Mcp:Http:RequireHttpsMetadata=false` setting is accepted only by a
Development host for disposable local integration tests; it must never be used
for a deployed instance.

Obtain tooling from the matching completed GitHub release,
verify `SHA256SUMS` before extraction, and keep
the archive together with its SBOM and provenance record. A source checkout is
appropriate for development rather than a substitute for a promoted release
bundle.

## Scoped Jobs and Script Library definitions

For one tenant, `netratel_jobs/definition_list` accepts `job.read` or `job.manage` and returns catalog metadata. The cross-tenant list and definition details still require management access. Check execution and scheduling grants separately.

In the Script Library, select **Shared / Generic**, a tenant library, or **All accessible scripts**. Shared sources have instance ownership. Tenant sources have an explicit tenant ID. A tenant job's picker combines its tenant library with authorized Shared sources. **Copy to Tenant** creates a new source ID and revision history from the selected Shared revision.

After configuring a CLI profile, run these commands in the operator terminal. The example IDs refer to synthetic resources.

```sh
netratel scripts shared-list --body '{}'
netratel scripts tenant-get --tenant-id 7 --body '{"scriptId":"61"}'
netratel jobs definition-list-accessible --body '{"page":0,"pageSize":25}'
netratel jobs definition-list --tenant-id 7 --body '{"search":"disk","page":0,"pageSize":25}'
netratel jobs definition-get --tenant-id 7 --body '{"jobId":"71"}'
```

HTTP and stdio expose the same operations using underscores, such as `netratel_scripts/shared_list` and `netratel_jobs/definition_get`. Put the CLI `--body` fields under `request.data` and put `tenantId`, where applicable, under `request`. Instance-level operations require a control-plane policy and the applicable instance permission for script editing or job management. Tenant operations use the policy and permission for the selected tenant. Keep IDs and revisions returned as decimal strings unchanged.

`shared_validate` and `tenant_validate` accept `content`, `scriptType` and an optional `contentHash` under `request.data`. They return the SHA-256 digest of the exact UTF-8 bytes and the content length. Target-specific review remains part of run admission. Target-bound validation can return a bounded `definitionValidation` issue with field, code and remediation, alongside the correlation ID.

For definition mutations, preview with `confirm: false`, review the scope and revision, and repeat the same request with `confirm: true`, `request.planToken`, and `request.idempotencyKey`. The equivalent CLI flags are `--confirm`, `--plan-token`, and `--idempotency-key`. Use the observed `sourceRevision` for source updates, moves, copies and deletion. `definition_create` saves an inert job in the specified tenant. Pass the job's observed `definitionRevision` as `expectedRevision` for edits, duplication and retirement. When linking a library script, also supply the exact `scriptId` and `expectedSourceRevision` of a Shared or same-tenant source. The link requires `script.execute` in the job's tenant. Target-specific review takes place separately during execution admission.

`definition_details` returns the step and parameter IDs for the selected job. `definition_step_update` accepts `enabled` and `ordinal`. `definition_step_delete`, `definition_parameter_update`, and `definition_parameter_delete` require the parent job ID and the associated child ID. `definition_target_set` saves a tenant-validated target. Disable an active schedule before changing its target, then review and reauthorize the schedule against the new target. `definition_duplicate` copies the job's authoring details into a new inert job. Configure the target, schedule, execution account and protected defaults for the copy before using it.

For managed script and Job input errors, the CLI keeps its JSON error envelope. Parse the `error.responseBody` string to read the bounded `code`, `correlationId` and `validation` object when available. For example, `job_parameter_type_invalid` identifies `parameter.type`. Use one of `string`, `int`, `bool`, `json`, `select` or `secret`. Supply `parameter.optionsJson` as a JSON array of non-blank strings for a selection. Omit the default or provide a value that matches the type and choices. Correct the input and request a new preview.

`definition_create` and `definition_update` accept `detailedDescriptionMarkdown` under `request.data` or in the CLI `--body` JSON. Use `definition_get` or `definition_details` to read it back. Omit it to retain the current documentation on update and supply `""` to clear it. Shared creation uses the same preview and confirmation fields at instance scope. Supply `request.data` and omit tenant and agent IDs.

An active schedule approved on a build with scoped source review stores a fingerprint of its script content and execution metadata. If that material changes, the occurrence history reports `schedule_script_review_required`. Review the updated sources and explicitly reauthorize the schedule before retrying. Reauthorize an existing schedule during its next review to record its source fingerprint.

## Explicit setup and profiles

Run `netratel setup` or `netratel auth login` to connect a client. Setup is explicit; normal commands and MCP startup never open a wizard. The first page asks only for **Instance web URL**, with the textbox focused. Paste the HTTPS Web root or its `/mcp` URL and press Enter. Setup normalizes either form once, infers the invoked surface and uses the persistent default profile; review the derived destination after discovery.

Bare `dotnet NetRatel.Mcp.dll setup` selects a personal stdio client; bare `dotnet NetRatel.Mcp.Http.dll setup` selects a personal HTTP MCP client. Deployment-host provisioning requires explicit `--mode host` or `--target http-host`. Running personal setup inside the supported HTTP MCP container saves to its separate durable client-data volume; it does not create or replace the host's outbound identity.

Alternative transports, isolated profiles and storage paths remain available through Advanced or explicit flags:

```sh
netratel setup --transport cli --profile operator
netratel setup --transport stdio --profile mcp-operator
netratel setup --transport http --profile http-operator
```

After discovery, open/copy the trusted browser approval link and use its short code in the signed-in account UX. Approve the actual tenants/permissions/expiry, return to the terminal, then review and save. A sole allowed instance/grant needs no extra choice. The link works from another device for SSH/container sessions, and rejected/expired requests have a bounded retry. The protocol is NetRatel integration-credential pairing; it does not issue an external OAuth/OIDC token. Existing-credential and managed external-provider profiles remain available without resetting their authentication mode. Required external-provider details are requested progressively rather than sending the user to create a JSON file.

CLI and stdio use API-purpose credentials. HTTP MCP client setup uses a separate HttpMcp-purpose credential and canonical `/mcp` resource; it cannot configure the host's outbound service identity. Deleting a local profile does not revoke a server credential. Revoke/rotate from `/account/integration-credentials`.

The Termina setup UI supports Enter/Next, visible Back/Cancel/Advanced, keyboard navigation and PageUp/PageDown scrolling for long reviews. It retains fields and focus after validation errors and marks environment-managed settings read-only. Native tooling resolves its configured location first, then a writable per-user configuration default. Supported container clients use the personal volume `netratel-http-client-data` at `/var/lib/netratel/clients`; the default HTTP profile is `profiles/httpmcpclient/default.json` beneath it. The summary shows the resolved location. Setup checks storage before approval/save, masks manual secret entry and emits no secrets in examples. Cancelling before save preserves the prior profile; replacing a profile requires deliberate confirmation. On a non-TTY, interactive setup exits with code `2` and help on stderr; cancellation exits `130`, other setup failures `3`. Normal stdio serving uses pipes without a TTY and writes JSON-RPC only to stdout.

The noninteractive existing-credential equivalent reads a protected file:

```sh
netratel setup --non-interactive --transport cli --profile operator \
  --instance https://netratel.example.invalid \
  --credential-file /run/secrets/netratel-api-credential
```

Use `--replace` only after reviewing replacement of the selected profile. Do not pass a raw credential as a command argument. `--config PATH` selects an explicit destination instead of the standard isolated profile path. Exported environment/container configuration needs an explicit apply/recreate step; setup cannot edit a parent shell or running container.

`netratel config validate` emits redacted structured effective/source information with exit `0` for valid local configuration or `2` for invalid configuration. `netratel doctor` performs bounded read-only checks and reports unavailable/unauthorized stages separately. For stdio, when the shipped executable is available in the current installation, adjacent stdio archive or HTTP tooling image, doctor uses the isolated effective configuration to perform a real MCP initialize, initialized notification, tool listing and offered `netratel_auth` status call. Missing executables or unexecuted protocol checks remain unavailable/pending; denied calls are reported as unauthorized. Incomplete verification exits `2`; saving the profile alone does not complete transport verification. `netratel profile list` lists local profiles; `netratel profile select NAME` prints an explicit config invocation or dedicated selector rather than silently switching every consumer. See [shared configuration](configuration.md) for keys, precedence, origin/purpose binding and atomic persistence.

The stdio distribution and HTTP tooling image provide explicit `setup`, `config validate`, `doctor` and profile commands through their supported executable entry points. The stdio archive ships the `NetRatel.Mcp` apphost and `NetRatel.Mcp.dll`; use the extracted apphost or `dotnet /absolute/path/NetRatel.Mcp.dll`. Setup emits that actual executable when found. A standalone CLI installation without the stdio archive reports that the stdio executable must be installed before its launch snippet can work. The HTTP tooling image uses its `stdio` dispatcher instead; `setup --target cli|stdio|http-client` selects a personal client, while `setup --mode host` or `--target http-host` selects deployment administration. See [HTTP MCP setup](../mcp-http/setup.md) for the URL-first container command, generated apply action and resumable live verification.

The same versioned stdio archive supplies `dotnet NetRatel.Mcp.dll http-bridge --profile NAME` for consumers limited to stdio launch commands. It uses an isolated protected HTTP MCP client profile. See [supported HTTP MCP transport](http-mcp-bridge.md) for verified archive acquisition, setup, limits, recovery and the private owner migration receipt.

## Integration credentials

An authenticated user can open **Admin → Integration** at
`/account/integration-credentials` to create a least-privilege credential. The Admin group retains each destination's existing permissions; it does not require the Operator role for personal Integration access. Select each required tenant and permission
individually, a bounded expiry, and an explicit purpose. One credential can
carry several tenant and server-level grants. The generated secret
has the `nrt_ic_` prefix, is displayed once, and must be stored in an
owner-only secret mechanism; NetRatel retains only a one-way verifier.

`API / CLI / stdio MCP` credentials are accepted by the business API boundary.
`HTTP MCP` credentials are deliberately not accepted there: P08 pairs them to
the canonical HTTP MCP gateway and delegation resource. Neither purpose is an
agent enrollment code, native Client token, browser session, or a substitute
for an external OIDC credential.

For a current API-purpose credential, use a secret-injection mechanism rather
than a command-line argument:

```sh
export NETRATEL_INTEGRATION_TOKEN="read-from-your-secret-store"
curl --fail-with-body \
  -H "Authorization: Bearer ${NETRATEL_INTEGRATION_TOKEN}" \
  https://netratel.example.invalid/api/v2/agents/42/00000000-0000-0000-0000-000000000000/telemetry
unset NETRATEL_INTEGRATION_TOKEN
```

The credential cannot exceed the owner’s current tenant permission, is
rechecked against current membership/role state at use, and stops working on
expiry, revocation, or local-account disablement. Revoke it from the same
account page; rotation is create a replacement, update its consumer, then
revoke the old credential.

## CLI configuration

The Linux x64 CLI review archive and the local `NetRatel.Cli` .NET tool package
are framework-dependent and require the .NET 10 runtime. Configure either
with a JSON file or the following environment
variables: `NETRATEL_CLI_API_BASE_URL`, `NETRATEL_CLI_OIDC_TOKEN_URL`,
`NETRATEL_CLI_OIDC_CLIENT_ID`, `NETRATEL_CLI_OIDC_USERNAME`,
`NETRATEL_CLI_OIDC_APP_PASSWORD`, and optionally
`NETRATEL_CLI_OIDC_SCOPE`. Command-line options take precedence over those
values. The legacy `BT_*` variable names are compatibility aliases only; new
automation must use the `NETRATEL_CLI_*` names.

For local API-purpose integration credentials, set exactly one explicit mode:
`NETRATEL_CLI_API_BASE_URL` plus `NETRATEL_CLI_INTEGRATION_TOKEN` (the
previously documented `NETRATEL_INTEGRATION_TOKEN` is accepted as a fallback).
Do not set any `NETRATEL_CLI_OIDC_*` value at the same time; NetRatel rejects
an ambiguous configuration before making a network request. The CLI never
falls back to OIDC after a local credential is rejected. `netratel auth
whoami` shows the chosen mode, target, and a non-secret credential prefix;
`netratel auth token` deliberately refuses to print an integration credential.
Avoid `config set` for local credentials because command-line arguments can be
recorded by a shell. Use environment injection or an owner-readable config
file instead.

For optional acceptance of a produced portable package, open **Optional
integration validation** in GitHub Actions, select **Run workflow**, set
`suite` to `cli-tool`, and set `source_ref` to the full candidate commit SHA.
That commit must have exactly one successful **Release build** run; missing
or ambiguous builds fail before installation. The workflow authenticates the
original nupkg download and checksums, then tests global installation, a local
tool manifest, update from the latest completed different-version publication,
and reinstall on Linux, Windows and macOS with isolated feeds and caches.
Receipts retain source/SDK identity, package metadata/legal files, installed
file hashes and sizes, and synthetic API/config/auth/setup checks. This suite
does not build or publish a package. Live-backend and interactive TTY testing
remain separate owner acceptance.

The release rehearsal packages and validates Linux x64 for the CLI, and Linux
x64 plus Windows x64 for stdio MCP and its HTTP bridge. The Windows MCP archive
includes the protected DPAPI launcher and is built and smoke-tested on Windows.
See [bridge acquisition and migration](http-mcp-bridge.md) for exact runtime,
archive and profile commands. Other CLI/MCP runtime archives are not advertised
until their matching runners build and smoke-test them.

## Tenant secrets

Use `netratel secrets vault` with the exact tenant and saved connection IDs. Configure the provider and its permissions using the [tenant secrets guide](../operations/SECRETS.md).

```sh
netratel secrets vault connections --tenant-id 7
netratel secrets vault browse --tenant-id 7 --connection-id b59b9b79-2e0c-4d0b-950c-000000000007
netratel secrets vault entry --tenant-id 7 --connection-id b59b9b79-2e0c-4d0b-950c-000000000007 --locator 42
netratel secrets vault profiles --tenant-id 7
```

Connection and entry writes accept the corresponding REST JSON object from `--stdin` or an owner-only `--request-file`. Keep passwords and provider authentication out of command arguments and shell history. For deletion or disable, `preview-removal` returns the exact request and confirmation token for `confirm-removal`. `reveal --confirm` explicitly displays the value and requires an authorized human account. Use the typed reference as the reveal request body.

| Operation | Web | REST | CLI | stdio and HTTP MCP |
| --- | --- | --- | --- | --- |
| Provider, entry and credential metadata | Secrets & credentials | Secret vault routes | `secrets vault` reads | `netratel_secrets` connections, browse, entry and profiles |
| Connection/default/test, entry writes and profile changes | Secrets & credentials | Secret vault writes | `secrets vault` writes | Metadata and references |
| Human value reveal | Explicit Reveal action | Authorized reveal route | `secrets vault reveal --confirm` | Metadata and references |
| Provider inputs for a job run | Run Job reference picker | `providerInputs` on the job run request | `job-runs start --provider-inputs` | Reference discovery with `netratel_secrets` |

MCP `netratel_secrets` requires `secret.browse` and current policy for the tenant. Credential profile selection additionally requires `secret.use` and `execution.run-as`. Follow the returned cursor with the same folder, limit and search. See [HTTP MCP access](../mcp-http/README.md) for deployment and delegation.

Use the setup client from the vault-enabled version to run HTTP doctor against its full catalog. The advertised tool schemas exceed the v0.1.6 doctor's 512 KiB response budget.

## Execution groups and multi-node jobs

The operator capability is now **HA Groups**. Compatibility command/tool and
route names remain unchanged. One HA invocation selects one healthy worker;
explicit nodes and selectors retain multi-node execution.

[Jobs, target selection and node runs](../operations/JOBS.md) defines the common
semantics for Web, REST, CLI and both MCP transports. The new managed command
families use the same canonical services:

The reviewed operator job lifecycle uses the Production operator surface.
Development's legacy job read surface retains its existing contract.

| CLI family | MCP tool | Operations |
| --- | --- | --- |
| `execution-groups` | `netratel_execution_groups` | list/get/create/update/delete, explicit membership and lifecycle state through the typed body |
| `job-targets` | `netratel_job_targets` | properties/nodes/identities/preview/resolve-preview/validate; groups/group for job-operator group discovery |
| `operator-jobs` | `netratel_jobs` | caller-owned definitions with target and execution-policy fields |
| `operator-job-runs` | `netratel_job_runs` | reviewed typed runtime launch, parent/node status, node-steps/node-logs and cancellation |

Use `--tenant-id` on each family, `--group-id` for an exact group, and
`--body-file` for the operation's closed typed JSON payload. The operator job
families retain their persisted `--agent-id` ownership context; it is not a
fallback execution target. Discovery returns stable IDs and hostnames. Old
single-agent `jobs`/`job-runs` commands retain their compatibility contract.
Use each command's `--help` and the server's property catalogue for exact
supported fields; arbitrary selector property paths are rejected.

Use `netratel_jobs/definition_list` for the canonical directory in one tenant. A current `job.read` or `job.manage` grant permits metadata listing under the operation policy. Check `canManage` before offering edits. The cross-tenant catalogue, definition details, script content, schedule and execution operations keep their own grant checks.

For a canonical tenant job, use the Production `netratel_job_runs/start` operation or CLI `operator-job-runs start` with the exact tenant, job and an authorized target context. Preview first. The plan binds the current job, exact target set, source revisions and hashes. Both `maxJobTargetCount` and `maxFanOut` must be explicitly positive. A `job_policy_target_count_required` or `job_policy_fan_out_required` response identifies the policy bound to review before obtaining a new plan. Reviewed MCP start accepts library-script workflows with typed non-secret inputs. Use an authorized protected-input workflow for jobs with saved secret bindings.

To cancel a reviewed canonical start, preview `netratel_job_runs/cancel` with its parent run ID, original caller, credential and target context. The caller needs current `job.manage` and an explicit cancel operation grant for every member. Confirm with the same reason, plan token and idempotency key. If the response is lost, repeat the identical confirmation. Inspect the parent and each node for terminal receipts before reporting cancellation. A history read alone does not authorize cancellation of scheduled or Web runs.

Supply the exact `jobId` in the Production `query` or `list` request to include authorized canonical runs from Web, REST, MCP, CLI and scheduling. The selected agent must participate in the execution. For multi-node runs, use `nodes`, `node_steps` and `node_logs` with the run's exact parent, node and step identifiers to check status, stdout, stderr and exit code. The legacy credential-owned run list remains available through its ownership context.

If a job-run read is denied for the current caller and target, open the
authorized incident's retained automation report. Use its exact execution
reference to check which attempt the report describes. Ask the execution owner
for evidence that the report cannot supply.

Group/target management routes are under
`/api/v2/tenants/{tenantId}/execution-groups` and
`/api/v2/tenants/{tenantId}/job-targets`. New job definitions contain one
versioned `target` and optional `executionPolicy` (ThreadCount and
NodeFailurePolicy). Runtime launches supply a distinct typed `runtimeTarget`.
The ordinary REST definition/history routes remain `/api/v1/jobs` and
`/api/v1/jobruns`.

Previews dispatch no physical work. A confirmation binds the complete target
plan and current policies, definition/inputs and execution settings. Explicit
node sets require authority for every node. HA pools include only eligible
authorized workers and choose one healthy survivor at admission. Target-count/
fan-out overflow, exhausted configured concurrency quota or stale review rejects
the admission. HA previews distinguish physical `targetCount: 1` from
`workerPoolCount`; grants cover the entire approved eligible pool. A client-side loop of singleton
confirmations is not the multi-node API. Repeated confirmed admission returns
the original parent and target set; later deliberate fresh invocations resolve
current membership. Multi-node output requires node and step-run identity;
an ordinal alone cannot choose a client. Current permissions and redaction
apply to structured results, logs and errors.

`node_logs` takes `jobRunId`, `nodeAgentId`, `stepRunId`, optional opaque
`cursor`, `limit` (1–1,000) and `maximumBytes` (1–65,536). Use the returned
`nextCursor` unchanged. Managed output IDs and sequences are decimal strings
to preserve their exact values in JavaScript clients; equal step ordinals or
equal stdout/stderr sequence values do not identify the same record.
`MaxFanOut` and `MaxJobTargetCount` bound a whole request. The optional
`MaxConcurrentJobTargets` bounds retained active reservations; an Unknown
execution retains its reservation until reconciled.

## Client operations, monitoring, and flows

The `services`, `monitoring`, `flows`, `ai`, and `clients-v2 metadata` /
`clients-v2 set-metadata` commands use the same closed operation catalog as
HTTP and stdio MCP. Each command requires `--tenant-id`. Client operations
also require the registered `--agent-id`; use the UUID returned by client
discovery, rather than a hostname. `--help` describes the operation, its
permission, and its accepted flags. Responses retain the API's JSON structure
so scripts can inspect status, revisions, cursors, and operation identifiers.

| Task | CLI commands | Required tenant permission |
| --- | --- | --- |
| Read client tags and friendly name | `clients-v2 metadata` | `telemetry.read` |
| Change tags or friendly name | `clients-v2 set-metadata` | `client.manage` |
| View or refresh service inventory | `services inventory`, `services refresh` | `telemetry.read` |
| Start, stop, restart, or inspect a service operation | `services start`, `stop`, `restart`, `operation` | `client.manage` |
| Read monitoring configuration, evidence, alerts, and clients | `monitoring configuration`, `summary`, `series`, `events`, `clients`, `client-series` | `monitoring.read` |
| Create or edit rules and static groups | `monitoring save-rule`, `save-group`, `delete-rule`, `delete-group` | `monitoring.manage` |
| Acknowledge or clear an occurrence | `monitoring acknowledge`, `clear`; aggregate offline alerts use `acknowledge-offline`, `clear-offline` | `monitoring.ack`, `monitoring.clear`, respectively |
| Create or revoke monitoring silence | `monitoring save-silence`, `delete-silence` | `monitoring.bypass` |
| Inspect drafts, versions, run history, templates, or connectors | `flows list`, `get`, `versions`, `version`, `runs`, `run`, `template`, `connectors` | `flow.read` |
| Validate or simulate a draft | `flows validate`, `dry-run` | `flow.read` |
| Create, save, clone, or enable a draft | `flows create`, `save-draft`, `clone`, `set-enabled` | `flow.edit` |
| Publish an immutable version | `flows publish` | `flow.publish` |

Mutating commands in these groups request an authority-checked review unless
`--confirm` is supplied. Read the returned review and repeat the same request
with `--confirm` when the change is approved. The API rechecks current grants
and target scope for execution. A review does not reserve a configuration
revision or grant permission that the credential lacks. Monitoring targets
that include every eligible tenant client additionally require
`monitoring.targets.all`.

Use `--body` or `--body-file` for the operation's typed **data object only**.
Tenant and target identifiers belong in flags. The two body options are
mutually exclusive; files must contain UTF-8 JSON and fit within the bounded
request limit. Use the current configuration revision as
`expectedConfigurationRevision`; monitoring group/rule writes carry their
next resource revision as described below. On a revision conflict, read again,
reconcile the intended change, and request another review.

### Historical metrics

The CLI and both MCP transports expose the same historical catalogue, query and policy as [Monitoring](../operations/MONITORING.md#historical-metrics). Discover the exact tenant and computer first. In your CLI terminal, run the catalogue, then substitute the interface RX and TX series IDs from its results.

```bash
netratel monitoring metrics-catalog --tenant-id 7 --agent-id 11111111-1111-4111-8111-111111111111
netratel monitoring metrics-query --tenant-id 7 --agent-id 11111111-1111-4111-8111-111111111111 \
  --body '{"seriesIds":[41,42],"fromUtc":"2026-11-18T09:00:00Z","toExclusiveUtc":"2026-11-18T10:00:00Z","maximumPointsPerSeries":120}'
netratel monitoring metrics-status --tenant-id 7
```

For stdio or HTTP MCP, call `netratel_monitoring` with operation `metrics_catalog`, then `metrics_query` with a request containing `tenantId`, `agentId` and the same typed range under `data`. Follow the catalogue's `nextCursor` in the same tenant and computer. Use an increasing UTC interval spanning at most 730 days, starting no earlier than 731 days ago and ending by the current time. If you receive `invalid_metrics_range`, shorten the interval or advance the start and retry. Retention determines which samples remain available. Query at most 12 series, with two to 2,000 display points per series and a total response budget. `summary` covers the entire requested range using the retained resolution. RX/TX rates use B/s. `transferredBytes` is an exact decimal string or null when unavailable. Inspect `coveredMicroseconds` and `quality` when comparing totals. Clipped retained intervals can have estimated timing.

To compare transports, start with a synthetic catalogue request and replace the example IDs with those returned for the same Client. Use a completed UTC window inside retention and send identical bounds to REST and both MCP sessions.

```json
{"operation":"metrics_catalog","request":{"tenantId":7,"agentId":"11111111-1111-4111-8111-111111111111"}}
```

```json
{"operation":"metrics_query","request":{"tenantId":7,"agentId":"11111111-1111-4111-8111-111111111111","data":{"seriesIds":[41,42],"fromUtc":"2026-11-18T09:00:00Z","toExclusiveUtc":"2026-11-18T09:01:00Z"}}}
```

The opt-in `ReviewedMcpAccessProtocolTests.Retained_series_match_REST_across_stdio_and_streamable_HTTP` regression uses a disposable database with CPU, memory, disk, RX, TX and service observations. It compares units, sample coverage, whole-window summaries, points and service detail with the authenticated REST response. A five-second synthetic network sample at 200 B/s inbound and 400 B/s outbound gives 1,000 RX bytes and 2,000 TX bytes. Each session must reject a foreign tenant, a Client from another tenant and a series outside the selected Client.

Reads use `monitoring.read`. Tenant managers use `metrics-settings` / `metrics_settings` to read the current revision, and `save-metrics-settings` / `save_metrics_settings` to submit `expectedRevision`, `enabled`, ordered `baseDays`, `fiveMinuteDays`, `hourlyDays`, exact `watches` and a reason. Inspect the preview before adding CLI `--confirm` or MCP `confirm: true`. Confirmed writes require `monitoring.manage` and the current operation and target policies.

### Service investigation and control

Read inventory first to obtain the exact service name and reported platform.
Supported control platforms are `Windows` and `LinuxSystemd`; use canonical
names such as `Spooler` or `sshd.service`. A caller-generated operation UUID
identifies one action. Reuse it when checking or retrying that same request;
create a new UUID for a different action.

```sh
netratel services inventory --tenant-id 7 --agent-id "$AGENT_ID"
netratel services restart --tenant-id 7 --agent-id "$AGENT_ID" \
  --service-name sshd.service --platform LinuxSystemd \
  --operation-id "$OPERATION_ID" --reason "Investigate service alert"

# After reviewing the returned request:
netratel services restart --tenant-id 7 --agent-id "$AGENT_ID" \
  --service-name sshd.service --platform LinuxSystemd \
  --operation-id "$OPERATION_ID" --reason "Investigate service alert" --confirm
netratel services operation --tenant-id 7 --agent-id "$AGENT_ID" \
  --operation-id "$OPERATION_ID"
```

An accepted or queued operation is still pending. Inspect `services operation`
for the outcome and fresh evidence before reporting that the service changed
state. For an uncertain delivery outcome, inspect the existing operation ID
before submitting more work. To update stale inventory, review and confirm
`services refresh`, then read `services inventory` again.

### Tags, groups, and flow drafts

```sh
netratel clients-v2 metadata --tenant-id 7 --agent-id "$AGENT_ID"
netratel clients-v2 set-metadata --tenant-id 7 --agent-id "$AGENT_ID" \
  --body '{"friendlyName":"Application server","tags":["linux","production"]}'
netratel monitoring configuration --tenant-id 7
netratel monitoring clients --tenant-id 7 --limit 50
netratel monitoring save-group --tenant-id 7 --group-id "$GROUP_ID" \
  --body-file group-change.json
netratel flows get --tenant-id 7 --flow-id "$FLOW_ID"
netratel flows connectors --tenant-id 7
netratel flows save-draft --tenant-id 7 --flow-id "$FLOW_ID" \
  --body-file flow-draft.json
netratel flows publish --tenant-id 7 --flow-id "$FLOW_ID" \
  --body '{"expectedRevision":9}'
```

For `monitoring save-group`, `group-change.json` contains `group`,
`expectedConfigurationRevision`, and `reason`. The `group` contains
`tenantId`, `groupId`, its next `revision`, `name`, and the selected
`agentIds`. Use `revision: 1` for a new group and the current group revision
plus one for an edit; `expectedConfigurationRevision` remains the current
tenant configuration revision. Keep the nested tenant and group identifiers
equal to the flags. Rules follow the same resource revision pattern. When
changing a rule's evaluation inputs (conditions, targets, hold/freshness
settings, or offline settings), also increment its `evaluationRevision` and set `resetPolicy` to
`SuspendOccurrenceAndRequireNewWindow`; otherwise retain its evaluation
revision. A new rule starts both revisions at 1.

Acknowledge and clear actions use the current occurrence ID and exact series
identity returned by monitoring evidence, with its configuration and operator
revision fences. `expectedStateRevision` is retained for compatibility;
ordinary telemetry updates alone do not invalidate the action. For a
per-client series, use `acknowledge` or `clear` with its nonempty `--agent-id`,
`--rule-id`, and exact `--resource-key`. When the returned series has the
all-zero agent UUID and `resourceKey: "clients:offline"`, use
`acknowledge-offline` or `clear-offline` instead:

```sh
netratel monitoring acknowledge-offline --tenant-id 7 --rule-id "$RULE_ID" \
  --body-file occurrence-action.json
netratel monitoring acknowledge-offline --tenant-id 7 --rule-id "$RULE_ID" \
  --body-file occurrence-action.json --confirm
```

The body contains `occurrenceId`, `reason`, and the observed
`expectedConfigurationRevision` / `expectedOperatorRevision`. The dedicated
offline operations accept no agent ID or resource override. The API verifies
the saved tenant/rule/offline occurrence before review and dispatch, then
uses the same occurrence/revision checks as the Web action. These are tenant
rule actions: a tenant-level policy for the exact operation is required;
client-only or tag-only grants do not authorize them, and exact-client denies
do not match a tenant aggregate action. MCP names these operations
`acknowledge_offline` and `clear_offline`.

Tenant monitoring and flow operations require an explicit tenant-wide MCP
policy for the selected operation, in addition to the current application
permission. A policy for one exact client does not grant tenant configuration,
history, or group/rule administration. `monitoring client-series`,
`acknowledge`, and `clear` also check the exact selected client's current
target policy. The optional `--search` filter belongs to `monitoring clients`
and accepts at most 256 characters. `monitoring series` and `monitoring events`
accept additive full-result filters `--view`, `--client-id`, `--severity`, `--text`,
`--from-utc`, `--to-exclusive-utc` and `--sort`, combined before paging. For example:

```sh
netratel monitoring series --tenant-id 7 --view Firing --severity Warning --text backup --limit 20
```

The equivalent `netratel_monitoring/series` or `/events` MCP request uses `view`,
`clientId`, `severity`, `text`, `fromUtc`, `toExclusiveUtc`, `sort`, `limit` and
`cursor`. Unfiltered reads retain Healthy series. Pass opaque `nextCursor` strings
back unchanged (maximum 1,468 characters) and keep all query fields, including
page size, unchanged. Restart pagination after a query change or cursor-version
upgrade. Invalid continuation is an explicit error, never an empty result.
See [Monitoring query semantics](../operations/MONITORING.md#full-result-queries-and-continuation)
for raised versus event/audit dates, offline membership, audit filters and counts.

For `flows save-draft`, the data contains `expectedRevision`, `name`, and
`graph`. Obtain a graph from `flows get` or `flows template`; inspect
`flows connectors` before adding a node. `flows validate` accepts the graph
object itself. `flows dry-run` accepts the typed sample-event request and
simulates it without sending operational work. Publishing creates an
immutable version; a monitoring binding that executes it separately requires
the applicable `flow.execute` authority.

### Folder browsing and mutations

`files-v2 browse` returns nullable `createdUtc` and
`lastModifiedUtc` values from the client. Listings inspect immediate entries
only: they do not recursively scan folder contents or calculate folder sizes.
An older client or a filesystem without available metadata can return null;
do not infer timestamps from those missing values.

Operator browse returns one bounded page. `--page-size` (MCP `pageSize`)
is the maximum number of immediate entries to return, from 1 through 100,
with a default of 100. The operator response includes:

| Field | Meaning |
| --- | --- |
| `pageSize` | The result limit applied to this response; preserve it on subsequent pages. |
| `returnedCount` | The number of entries returned after the existing policy and name filters. |
| `truncated` | `true` when more eligible entries remain after this page. An exactly full final page returns `false`. |
| `continuationSupported` | `true` for policy-admitted operator browse. |
| `nextCursor` | Opaque continuation for the next page, or null when enumeration is complete. |
| `cursorExpiresAtUtc` | Expiry of the cursor chain, five minutes after its first page. Fetching a page does not extend it. |

Pass `nextCursor` unchanged as MCP `cursor`, API query parameter `cursor`, or
CLI `--cursor`. Keep the same identity, tenant, agent, path and page size. For
example, after a first `files-v2 browse` call, run the same command with
`--cursor '<returned-nextCursor>'`. The typed client retains its existing
`BrowseAsync` overload and adds an overload accepting `cursor` before the
cancellation token.

Each page performs current authorization, root checks and a fresh native
immediate-directory enumeration, bounded to 4,096 entries. Entries are ordered
with directories first, then ordinal case-insensitive name and ordinal
case-sensitive name/path tie breakers. POSIX names differing only by case
remain distinct. Cursors bind the caller, exact target and request, current
policy/root fingerprint and the ordered listing's names, paths and metadata.
There is no retained server snapshot, file content or transferable authority.

A changed listing or policy returns HTTP 409 `file_cursor_stale`; an expired
chain returns HTTP 409 `file_cursor_expired`. Restart without a cursor and
discard earlier pages from that chain. Tampered cursors or a different caller,
path or page size return HTTP 400 `invalid_file_cursor`. Current revocation,
tenant, path and gateway authorization still apply to every page. Directories
larger than the native bound return `file_listing_too_large`, without a partial
success. The fingerprint compares completed enumerations; it does not promise
an atomic filesystem snapshot during concurrent writes.

These semantics apply to `files-v2 browse` and operator-enabled
`netratel_files/browse` over HTTP MCP or stdio. Existing native clients already
stream the complete bounded listing, so continuation requires the updated API
and tool schema without an additional native protocol capability. The legacy
Development fixture route retains its separate response and rejects `cursor`.

Use `files-v2 preview-create-directory` followed by
`confirm-create-directory` to create a folder. Use `preview-delete` followed
by `confirm-delete` to delete a file or an **empty** folder. These established
file commands require the returned plan token and idempotency key as well as
`--confirm`; inspect each command's help for its exact arguments. They retain
their existing policy-root and target checks. Folder deletion does not
recursively delete contents. Filesystem roots, approved roots, and final
symlink/junction targets are protected from directory mutations.

File operations use the following canonical tenant permissions, including
their corresponding preview and confirmation operations. CLI and stdio MCP
file requests retain configured gateway roots and operation policy. A Web File
Browser session uses its signed-in account's tenant and client RBAC.

| Operation | Required application permissions |
| --- | --- |
| Browse, stat, read, and download | `file.read` |
| Create a folder, upload, or write | `file.write` |
| Delete a file or empty folder | `file.delete` |
| Collect a client file into an internal artifact | `file.read` |
| Copy | `file.read` and `file.write` |
| Move | `file.write` and `file.delete` |
| Clean up an artifact | `file.delete` |

Collection retains the `netratel.mcp.write` protocol scope, operation policy,
and existing plan/confirmation requirements. Copy and move retain their
existing source and destination root checks. The Web file browser uses the
same tenant grants to show its New folder and Delete empty folder controls
and checks client capabilities before offering them.

For CLI and stdio, an API-purpose integration credential uses its owner's
current file permission intersected with that credential's exact tenant grant.
The V2 file routes additionally require a matching MCP operation policy for
the persisted client and explicit permitted path roots. Preview and confirmation
remain bound to the same owner, credential, tenant, client, policy, and path.
HTTP MCP uses its existing authenticated relay and verified delegated account;
a raw M2M service token alone cannot supply that account authority.

### Netclaw connection and AI investigations

The `ai` group uses the same tenant Netclaw connection and investigation
records as `/ai/ops`. `ai connection`, `clients`, `list`, and `get` require
`telemetry.read`. Pairing, testing the connection, and enabling it require
`tenant.admin`. Create and archive operations require both `client.manage`
and `telemetry.read`; sending messages, responding to an approval, and
reconciling delivery additionally require `secret.use`. Alert-linked
investigations also require `monitoring.read` for creation, reading, and
subsequent actions.

Current MCP policy must permit the exact operation for every client in an
investigation's context. The API resolves saved context before reads and
mutations; it does not accept a replacement client list when opening an
existing investigation. `ai clients` omits denied clients, and `ai list`
omits an entire investigation if any of its context clients is denied.
These cached context checks do not require clients to be online.

```sh
netratel ai connection --tenant-id 7
netratel ai clients --tenant-id 7
netratel ai list --tenant-id 7 --skip 0
netratel ai create --tenant-id 7 --body-file investigation.json
netratel ai get --tenant-id 7 --investigation-id "$INVESTIGATION_ID"
netratel ai send --tenant-id 7 --investigation-id "$INVESTIGATION_ID" \
  --body-file message.json
netratel ai get --tenant-id 7 --investigation-id "$INVESTIGATION_ID" --after 12
```

An investigation create body contains `requestId`, `title`, and `agentIds`,
with an optional alert `occurrenceId`. Select systems from `ai clients` and
use a new request UUID for each investigation; reuse the same UUID when
checking or retrying the same create request. A send body contains
`messageId` and `text`; preserve the message UUID for a retry. Review the
create/send request, then repeat with `--confirm` to dispatch it.

Read the investigation snapshot to see the processing state, observed events,
and pending approvals. A transcript page contains at most 200 events. Advance
`--after` to the last **returned event's** `sequence`, and continue until it
reaches the snapshot's `lastSequence`; advancing straight to `lastSequence`
can skip events when a transcript spans several pages. `ai list` returns
`{items,hasMore,nextSkip}` after scanning at most 100 rows per request.
Pass its `nextSkip` as the next `--skip` while `hasMore` is true, even when
policy filtering returns no visible `items`. This preserves bounded paging
without skipping accessible history or treating a filtered page as the end.
For a pending approval, use `ai respond --investigation-id ... --call-id ...`
with `{"selectedKey":"..."}` from the options actually returned by that
approval. Select and confirm the intended option explicitly. For a
`DeliveryUnknown` state, review and confirm `ai reconcile` before attempting
another message. Archive requests carry the expected message ID and require
explicit acknowledgement when delivery may have occurred.

Administrators can use `ai pair --body-file pairing.json` with `address`,
`pairingCode`, and the current `expectedRevision`, then `ai test-connection`
and `ai set-enabled` with `{"expectedRevision":...,"enabled":true}`.
Keep a pairing-code file private, remove it after pairing, and never include
the pairing code or device token in an investigation prompt. All three
administrative operations follow the same review / `--confirm` boundary.

## stdio MCP configuration

The stdio MCP server loads an explicitly selected isolated profile/file or complete dedicated `NetRatel:Mcp:Outbound` environment configuration. `NETRATEL_MCP_CONFIG` selects the compatibility absolute configuration-file path; it never reads ambient CLI or AgentClient credential variables. The legacy mixed-case `NetRatel_MCP_CONFIG` name is a
compatibility-only alias. Keep the JSON configuration file private and provide
only least-privilege credentials for its target API.

The stdio server remains isolated from CLI and AgentClient environment
credentials. To use an integration credential, select its API-purpose protected reference in that explicit owner-readable file or dedicated MCP environment; omit every `oidc*` field:

```json
{
  "apiBaseUrl": "https://netratel.example.invalid",
  "authenticationMode": "IntegrationCredential",
  "integrationCredentialFile": "/run/secrets/netratel-api-credential"
}
```

An isolated stdio configuration that contains both `integrationCredential` and
any `oidc*` value is invalid. The MCP process sends JSON-RPC only on stdout;
diagnostics remain on stderr and never include the complete credential.

For a machine-to-machine client-credentials flow on endpoints that explicitly
admit a service caller, create a private file such as `/etc/netratel/mcp.json`
with deployment-specific values. This mode alone does not authorize the V2
file operations or the account-bound services, monitoring, flows, and AI
operations above; use the API-purpose credential configuration for those:

```json
{
  "apiBaseUrl": "https://netratel.example.invalid",
  "apiM2MTokenUrl": "https://netratel.example.invalid/connect/token",
  "apiM2MClientId": "replace-with-a-least-privilege-client-id",
  "apiM2MClientSecretFile": "/run/secrets/netratel-mcp-service",
  "apiM2MScope": "netratel.api"
}
```

Protect that file with owner-only access. From an extracted Linux x64 review
archive, launch the server with:

```sh
NETRATEL_MCP_CONFIG=/etc/netratel/mcp.json NETRATEL_MCP_INSTANCE=prod \
  dotnet /path/to/netratel-mcp-linux-x64/NetRatel.Mcp.dll
```

Set `NETRATEL_MCP_INSTANCE=prod` for the production operator surface, including
folder creation and deletion. The default `dev` selects the Development
compatibility surface; the process does not infer this choice from the API URL.

The stdio protocol is written only to standard output; operational diagnostics
are written to standard error. Configure the MCP host to supply the file path
and to restart the process when credentials or the target configuration change.

For every canonical setting and alias, use [shared tooling configuration](configuration.md) and [HTTP MCP configuration](../mcp-http/configuration.md). [Web/YARP routing](../deployment/web-gateway.md) explains the single public origin, API allowlist and optional MCP route.

Stdio MCP diagnostics use the shared [logging Options/environment
contract](../deployment/CONFIGURATION.md#diagnostic-logging-and-docker-retention)
with Warning as the default. Diagnostics stay on stderr; stdout remains
protocol-only. CLI results and setup output retain their existing behavior.

## Delete one reviewed flow

CLI, stdio MCP and HTTP MCP share `netratel_flows/delete` and the Web/API tombstone lifecycle. It requires current tenant `flow.delete`, OAuth **Write** (`netratel.mcp.write`), and an allowing exact operation policy in **AutomationWrite**. Its confirmation class is explicitly **Destructive**: `DestructiveOperationsAllowed=false` denies it even when other grants match. Edit, publish, execute, Write scope or an operation policy alone cannot grant deletion. Default deny, explicit deny and parent/base-policy attenuation still apply. Existing credentials and edit-only roles gain no deletion grant automatically; preserve unrelated grants, policies and exact expiry when editing configured access.

In the terminal where the verified CLI is installed, create a synthetic body file and preview one exact target:

```sh
printf '%s\n' '{"expectedRevision":4}' > delete-flow.json
netratel flows delete --tenant-id 17 --flow-id 11111111-1111-4111-8111-111111111111 --body-file delete-flow.json
# After reviewing the authorized preview and explicit user intent:
netratel flows delete --tenant-id 17 --flow-id 11111111-1111-4111-8111-111111111111 --body-file delete-flow.json --confirm
```

The existing inline alternative is `--body '{"expectedRevision":4}'`. Both MCP transports accept the same closed request:

```json
{
  "operation": "delete",
  "request": {
    "tenantId": 17,
    "flowId": "11111111-1111-4111-8111-111111111111",
    "data": { "expectedRevision": 4 }
  },
  "confirm": false
}
```

Omitted/false confirmation performs an authorized metadata-only preview with the exact flow UUID, expected/current revisions and deletion/retention semantics. The name appears only with current read authority. Unauthorized calls reveal no existence, name or graph. Confirmed execution rechecks the current actor, credential, policy, tenant, instance/environment/resource constraints and revision; preview is not durable permission and `confirm=true` grants no authority.

AI clients must have explicit user deletion intent, discover the exact authorized target and revision, and explain that future processing stops while history follows existing retention. Never guess IDs, automatically clean up flows, or bulk delete. Deleted/already-deleted results describe persisted state. Permission/policy denial, stale revision and unfinished-work conflicts are structured failures. On transport uncertainty, reconcile the exact same intent through preview before retrying; never silently select a newer revision. See [Flows lifecycle and retention](../operations/FLOWS.md#delete-a-flow) for terminal unknown-delivery rules and retained historical routes.

## Synthetic monitoring sensors

Use the current sensor revision for changes. Read it with `sensors get` and
inspect the exact tenant and resource before confirming a mutation.

```sh
netratel sensors list --tenant-id 7 --body '{"pageSize":20,"search":"health"}'
netratel sensors get --tenant-id 7 --sensor-id "$SENSOR_ID"
netratel sensors pause --tenant-id 7 --sensor-id "$SENSOR_ID" --body '{"expectedRevision":2}' --confirm
netratel sensors review-target --tenant-id 7 --body-file ./sensor-review.json
```

For a DNS review, put the settings and optional private resolver scope in `sensor-review.json`.

```json
{
  "settings": {
    "name": "Public record",
    "source": { "kind": 1 },
    "target": { "type": "dns", "host": "status.example.test", "recordType": 1, "resolver": "10.20.8.53" },
    "conditions": []
  },
  "privateNetworks": ["10.20.8.53/32"]
}
```

Both MCP transports use `netratel_sensors` with the same typed operation data.
Use `review_target` with this object under `request.data` to get an approval
suggestion or an actionable block reason without running a probe. Send
the proposed approval to `save_target_policy`. Use a new policy ID and
revision zero for first use, or the ID and revision returned in `policyToUpdate`.
Confirm that policy write before calling `test` or saving an enabled definition.
The equivalent list call uses `{"operation":"list","request":{"tenantId":7,"data":{"pageSize":20,"search":"health"}}}`.
Use `test` to preview a redacted execution result and `run` to request a
monitored poll. [Sensor configuration and sample interpretation](../operations/SENSORS.md)

## Recurring job scheduling

The `jobs schedule-preview`, `schedule-get`, `schedule-update`,
`schedule-activate`, and `schedule-occurrences` commands share the job API contracts. HTTP and stdio MCP
expose the corresponding operations on `netratel_jobs`. The
[Jobs schedule guide](../operations/JOBS.md#recurring-schedules) covers CLI syntax,
confirmed MCP writes, and the required application and tenant policy grants.
Read the schedule before editing and pass its revision in `expectedRevision`.
Send `schedule.enabled=false` to disable future occurrences. Read the result
back and inspect `schedule_occurrences` for the linked aggregate run.


## Alert Flow starters and incident report discovery

Use the same `netratel_flows` operations over HTTP and stdio. The caller needs tenant `flow.read` to obtain a starter. Catalogue and preview also check `flow.execute`, `secret.use`, current connector authority, the exact operator policy and the saved receiver approval. Credentials and private peer endpoints stay at the connector. Select an authorized tenant and connector from the operator inventory.

```sh
netratel flows alert-template --tenant-id "$LAB_TENANT" --body '{"templateId":"unified-alert-incident"}'
netratel flows incident-templates --tenant-id "$LAB_TENANT" --connector-id "$CONNECTOR"
netratel flows preview-incident-template --tenant-id "$LAB_TENANT" --connector-id "$CONNECTOR" --body-file preview.json
```

| MCP operation | Request |
| --- | --- |
| `alert_template` | `tenantId` and `data.templateId` with `unified-alert-incident`, `sensor-incident` or `infrastructure-incident`. Returns a configurable schema-two graph. |
| `incident_templates` | `tenantId`, `connectorId` and optional `skip`. Follow `nextSkip` with the same connector to read more than 25 revisions. |
| `preview_incident_template` | `tenantId`, `connectorId` and `data` containing the same typed body as the CLI preview file. |

For `preview.json`, copy the selected catalogue item's complete `presentation` object into the property named `presentation`. Include `sourceKind` and an optional `scenario`. For `monitoring`, choose `disk`, `cpu`, `service` or `availability`. For `sensor`, choose `HTTP`, `TCP`, `DNS`, `ICMP` or `TLS`. Execution templates accept `job`, `request` or `script` without a scenario. Check `sourceKinds` and the exact schema, revision and two digests. A legacy generic v1 sensor preview uses the monitoring context. An approval-required response requires reviewing the paired connection's template browsing permission. Preview returns a bounded, redacted sample without HTML or incident dispatch.

Use `create` for a disabled draft. Supply the returned graph, name and current expected revision to `save_draft`, with reviewed connections, support groups and `incidentPresentation` on both actions. Re-read the draft after a connector change. It clears that action's old queue and selection. Run `validate_draft_routes` and `preview_draft_routes` with each sample alert. Then use `publish_v2` and `set_enabled_v2` with fresh revisions. Check `published_flows` under both `netratel_monitoring` and `netratel_sensors`. Use `save_rule` and sensor `create` or `update` with the exact version selected. Preview and confirm each write separately under the appropriate tenant grants. A conflicting revision or source-specific rejection requires a new review. Keep existing pins until a replacement succeeds.

## RatelDesk destinations and incident delivery recovery

Install and configure the CLI in an operator terminal using the
[CLI setup instructions](#explicit-setup-and-profiles). The examples use
synthetic IDs.

```sh
netratel flows support-groups --tenant-id 7 \
  --connector-id 11111111-1111-4111-8111-111111111111 \
  --body '{"revision":4,"q":"application","take":25}'
netratel flows incident-deliveries --tenant-id 7 \
  --body '{"filter":"Outstanding","page":0,"pageSize":20}'
```

Use `flows set-support-group` with `--tenant-id`, `--flow-id` and a body containing
`expectedRevision`, `actionId` and `supportGroupId`. Pass `null` for `supportGroupId`
to use Main Queue. Confirm with `--confirm`. This updates one action in a saved
monitoring or execution-event draft. Use `validate-draft-routes` to validate it or
`preview-draft-routes` with one synthetic `alert` or execution `input` to simulate it.
`validate` and `save-draft` accept both graph schemas. Use `publish` for
schema-one drafts. Schema-two drafts use `clone-v2`, `publish-v2` and
`set-enabled-v2`. `set-incident-connector` stages a reviewed selection for one
action. Choose the same connection ID to migrate a legacy pin and keep its
queue and template. The current draft and connector revisions fence the edit.
Publication records the stable connection ID. New actions capture the current
approved configuration as they start. Use `connector-impact` to preview dependent
publications, monitoring rules, sensors and deliveries.

Use `test-incident-connector --tenant-id 7 --connector-id <uuid>` to probe a
connector under Flow read, execution and secret-use permissions. Use
`connector-readiness` for the saved result and `verify-incident-connector`
with `--body '{"expectedRevision":4}' --confirm` to refresh it. For
`connector-impact` and `verify-incident-connector`, use an OAuth user with
`integration.manage` in the selected tenant.

`incident-deliveries` uses zero-based `page` with `pageSize` 20, 50 or 100.
`incident-delivery-health` returns the tenant's action backlog, readiness and
blocked monitoring routes. `netratel monitoring flow-binding` reads the active
and effective versions plus approved authority for `--rule-id`. Review this
response before calling `netratel monitoring follow-active`. Supply both
reviewed version IDs, the rule and configuration revisions, and the reason in
`--body-file`. Confirm the same request with `--confirm`.
Use `incident-delivery` with `{"runId":"…","actionId":"…"}` as its body to
read one delivery and its audit. For a resolution, save a request in
`delivery-review.json` using the action IDs in that response. Include a stable
UUID `operationId`, a `decision` of `Retry`, `LateFirstDelivery`, `Discard` or `DiscardAndClear`,
a `reason` and an `items` array of up to 20 entries. Each entry contains an
`id` object with the run and action IDs. A retry entry can also pin a
`correctedConnector` with an `id` and `revision`. When the retry preview returns
`late-first-delivery-available`, start a new `LateFirstDelivery` review for that
action and the original connection's current approved configuration. Confirm
with the new preview token. If a request might have committed, recovery uses
the original receiver evidence and its recorded resend and receipt deadlines.

```sh
netratel flows incident-deliveries-resolve --tenant-id 7 --body-file delivery-review.json
```

Review the per-item response. Add the returned `previewToken` to each eligible
entry in the file and retain the operation ID and reviewed arguments. To
confirm, run the same command with `--confirm`. If the transport response is
lost, send the same confirmed operation with the same tokens and ID. Read the
delivery again to observe the final result of a queued retry.

For stdio or HTTP MCP, use `netratel_flows` with the corresponding operation
name using underscores. Pass the JSON body as `request.data`, the tenant as
`request.tenantId`, and the connector ID for `support_groups` as
`request.connectorId`. Preview with `confirm: false`. The authenticated
confirmation uses `confirm: true` with the per-item tokens. The integration
credential needs the underlying tenant and source permissions and an
allowing policy for the chosen operation. See
[Flows](../operations/FLOWS.md#recover-a-failed-incident-delivery) for recovery
eligibility.

### Client release artifacts

Use `netratel client-releases` for the instance release catalog and artifact retention. Run `netratel client-releases --help` for exact operation names and `netratel client-releases get --body '{"version":"1.2.3"}'` to inspect a version. The same instance permission, policy and confirmation checks apply to CLI, HTTP and stdio. See the [client release artifact guide](../mcp-http/client-release-artifacts.md).

### Job retention

Use `netratel_jobs` with `job_retention_settings`, `job_retention_status`, `job_retention_preview` or `save_job_retention_settings` through HTTP or stdio. Supply `tenantId`, a current tenant `tenant.admin` grant and an allowing exact-tenant policy. Reads use `netratel.mcp.observe`, and saving uses `netratel.mcp.admin` with `confirm: true`. A preview takes `data: {}` for the current periods or `data.periods` for proposed periods. Saving takes `data.expectedRevision`, `data.enabled`, `data.periods` and `data.reason`.

The CLI equivalents are `netratel jobs job-retention-settings --tenant-id 1`, `job-retention-status`, `job-retention-preview` and `save-job-retention-settings`. Supply typed JSON with `--body-file` on preview and save, plus `--confirm` on save. Operator skills should read the current policy, show tenant and eligible counts before enabling maintenance, and keep the same revision through review. Use maintenance status to verify the result.

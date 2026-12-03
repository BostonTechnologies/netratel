# ADR 0009 — Credential-bound MCP execution identity

**Status** Proposed for [epic #971](https://github.com/BostonTechnologies/netratel/issues/971)

## Authority

Treat the required execution identity as a restriction on one dedicated integration credential in one tenant and environment. Keep its normal owner, resource, grants and expiry checks. An instance grant, alternate integration policy or caller-selected execution identity cannot satisfy the restriction.

The administrator reviews the credential, base policy revision, explicit clients or policy target tags, operation intent and tenant-vault profile together. Persist the binding with the existing policy administration and reviewed credential workflow. Store the stable profile ID, account identity and mapping revision. Keep a durable credential-level indication of the restriction independent of whether an allow policy is active. Disabled, expired and revoked policies therefore deny admission even if another policy applies. The credential and policy records must agree before admitting work. A privileged, reviewed change is required to replace or remove the binding.

Use the setup transaction in `IntegrationSetupService` to persist the policy and credential-level binding together before handing out the key. The bootstrap transaction already enlists the application policy context with the identity context. Opt-in is for a dedicated credential with a single tenant grant scope and a restricted target selector. Lifecycle changes must carry the binding revision through the existing reviewed request and receipt.

Check the binding before accepting an allow from the normal operator evaluator. Intersect owner authority, grants, tenant, policy targets, operations and bounds, then profile target and capability scope. Explicit client selection and matching tags are conjunctive. Multiple selected tags match any tag. Dynamic membership is still limited by profile scope. A missing or conflicting binding, missing target facts, unsupported operation, stale revision or empty restricted selection fails closed.

## Admission and continuation

- Use the existing integration credential authorization boundary and canonical API operation and target catalogues. Apply the same checks to HTTP MCP, API-backed stdio, CLI and direct REST. A permission check without an exact authorized target or an explicitly scope-filtered read is insufficient for a bound credential.
- `McpOperatorDelegationMiddleware` can revalidate the credential ID from a verified delegation before routing. Carry the authoritative binding into operation admission and asynchronous dispatch. Route handling without an exact target or a reviewed scope-filtered read cannot admit operations for this credential.
- Resolve targets from trusted resources for jobs, transfer leases and sessions. Filter cached fleet data and history before paging or counting. Restrict authority changes such as profile management, secret reveal, enrollment, tag edits and grant changes to their existing authorized administrative paths.
- Use the existing preview and confirmation digest, version check and replay store. Include the exact targets, operation, credential principal, binding version and profile mapping revision in the dispatch authority. Revalidate at dispatch, queue execution, terminal reattachment and transfer continuation.
- Use the tenant vault's existing provider and execution-only resolution. Resolve the current approved secret at execution time. A password rotation that leaves the approved account mapping intact follows the provider's version rules. A mapping change requires review. The Client receives protected launch material only for the admitted operation and verifies the observed native account. Provider or OS failure terminates admission without using the agent service identity.

The existing interactive `ExecutionAccountService` permission check excludes integration credential principals. Keep that check for caller-selected accounts. Introduce a server-owned admission path that resolves and verifies the policy-selected profile, and pass its pinned account and mapping revision through the protected execution contract.

## Operation and native execution boundary

| Existing surface | Required handling for a bound credential |
| --- | --- |
| Fleet, inventory, metrics, logs and history | Scope-filter cached records against authorized clients before paging. Any live endpoint collection requires its own native identity support. |
| Commands and terminal sessions | Reuse protected execution accounts and the terminal session registry. Bind lease ownership and verify the observed Windows SID or Unix UID. |
| Jobs, tasks and indirect execution | Resolve the reviewed target set, then verify every execution step and retry against the locked account. Deny paths with an incompatible pre-existing job identity or unsupported continuation. |
| File browsing, transfer and mutations | Apply the chosen OS account to native I/O, including each transfer continuation. Retain existing path, root, link and quota checks. Deny until native enforcement covers the path. |
| Process, service, registry, software and system actions | Admit only routes with an explicit native identity-capable executor and required approval. Classify each operation in the catalogue before enabling it. |
| Managed Windows Server sessions | Require the separately enrolled and approved mode in [#969](https://github.com/BostonTechnologies/netratel/issues/969), its supported OS authentication, human authorization and lifecycle. Preserve the attended flow from [ADR 0008](0008-attended-remote-support.md). |

The default for a new catalogue operation is denial until it has an explicit coverage classification. The OS account's permissions and network controls determine what an admitted shell or program can reach.

## Rollout and evidence

Legacy credentials and profile capabilities retain their current behavior. Roll out the additive authorization data before accepting newly bound credentials and require every serving API and Client path to support the restriction. Keep unsupported combinations unavailable. Audit the credential, policy revision, target, approved profile and observed account with correlation IDs and redacted outcomes. Fence queued and active work on authority changes and bound cleanup by the existing session and lease rules.

Use the four-server scenario in [#983](https://github.com/BostonTechnologies/netratel/issues/983) to verify both transports and the actual OS identity and permissions. The current Web policy editor and its configuration previews do not provide native execution evidence.

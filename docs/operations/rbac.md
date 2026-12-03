# Scoped RBAC

NetRatel evaluates access as one tuple: stable principal, permission, tenant,
resource, credential (when present), and operation policy. A role from tenant
A and a role from tenant B are never combined into a grant for either tenant.

## Principals and compatibility

Local accounts and validated OIDC identities each have a durable NetRatel
principal ID. OIDC identity linking uses issuer plus subject only; email is not
an authorization or linking key. Existing OIDC `Operator` group/role mappings
remain an explicit instance-administrator compatibility path during migration.
They are not copied into local accounts and do not create new assignments.

In **Admin → Access → OIDC users**, find the principal by name or email and
verify its issuer and subject before assigning a role. The assignment panel
shows the selected identity and scope. Credential admission can link an
authorized administrator directly to that principal. When profile claims are
absent, Access shows the subject and issuer as the identity.

## Role catalog

The protected built-ins are `InstanceAdministrator`, `TenantAdministrator`,
`Operator`, `Observer`, `ScriptEditor`, `IntegrationAdministrator`, and
`Publisher`. They cover tenant/user administration, client management,
telemetry, script editing/execution, jobs, terminal/file/remote-support,
secret use/reveal, audit, integrations, artifact publication, and MCP policy
administration. The catalog inserts only missing roles at startup; it never
rewrites an existing role or custom role during an upgrade.

An authenticated, enabled instance administrator has every registered interactive
application permission, including permissions introduced by an upgrade. The
effective-access response at `/api/v2/access/self` includes those permissions
without requiring additional role assignments. Integration credentials have
only their explicit grants intersected with their owner's current authority.

Custom roles use the same fixed permission vocabulary. Their creator must not
delegate permissions beyond the creator's active scoped authority. Assignments
are explicit principal-to-role-to-tenant records; a null tenant is an
instance-wide assignment. Removing the last instance administrator is rejected.

The application catalog provides action, scope and sensitivity metadata through
`GET /api/v2/access/permissions`. Pass `tenantId` for the assignable tenant
catalog visible to the caller. The integration credential catalog keeps its
own grant allowlist and uses the application catalog's labels and descriptions.
Existing persisted roles and grants retain their original permission identifiers.
See the [authorization inventory](authorization-inventory.md) for route coverage.

`GET /api/v2/access/self/tenants` lists active tenant memberships independently
of tenant administration. The upgrade derives memberships from existing
positive tenant assignments linked to stable principals. Membership alone
provides tenant discovery. Resource operations still require authorized grants.

## Local account lifecycle

In **Admin → Access → Users**, select the tenant scope for membership or the
instance scope to manage accounts across the installation. An instance administrator
can create an account pending activation and deliver the handoff privately.
Issue another handoff if the original expires. Reissuing an activation or
recovering a password invalidates older handoffs. Share only the token and the
appropriate activation or recovery link with the intended user.

In a tenant scope, a delegated administrator can issue an invitation for an
existing local account. The recipient signs in to that account and enters the
code at `/account/tenant-invitation` within three days. Issuance does not search
the installation's user directory. Redemption creates tenant membership only.
Assign roles separately from the tenant's **Assignments** tab.

For password or MFA recovery, provide an audit reason and the acting administrator's
local password and configured authenticator code. An OIDC administrator may use
a current, verified MFA sign-in with an authentication time within five minutes.
Password recovery preserves the account's MFA. MFA recovery revokes the authenticator,
recovery codes and browser sessions. Archive revokes sessions and retains the identity
and audit history.

To mark an existing local recovery account as the guard, set
`Authorization__LocalGuardPrincipalId` on the API to that account's stable
principal ID. The API prevents disabling, archiving and delegated recovery of
that account. The last-administrator check also applies independently of the
guard designation. Local-cookie administration mutations use the
`X-NetRatel-Account-Request: 1` header, which the Web client supplies.

Accounts created in the Web workspace require an explicit authorization policy
for protected operations. Existing accounts and account-creation clients retain
their compatibility treatment. Third-party onboarding still requires the resource
authorization checks and coverage specified in #994–#997.

### Roles, groups, effective access and audit

**Roles & permissions** lists protected roles, reusable instance templates and
roles owned by the selected tenant. Change a custom role in its owning scope.
The editor previews affected assignments and stages changes until **Apply changes**.
Category selection includes standard permissions. Select privileged, destructive,
execution and secret permissions individually. Archiving revokes grants and
retains their assignment records. Remove all assignments before deleting a role.

**Groups** adds tenant memberships to local groups and assigns eligible roles in
the same tenant. A group grant stops applying when either membership is removed.
**Effective access** displays direct, group and administrator grant sources for
the selected user and scope. OIDC inspection uses the saved unexpired authority
when available. Each operation checks the target, current session and applicable
operation policies. **Who can access?** searches members of the selected tenant
for a permission the caller holds. **Audit** shows recorded changes with before
and after values, captured reasons and revisions. Audit reads require `audit.read`
in the selected administration scope.

The PostgreSQL upgrade preserves existing role and direct-assignment rows. Once
the database contains tenant-owned roles, archived roles or groups, restore a
pre-upgrade backup to roll back. The previous schema cannot represent these grants
or preserve their revocation state.

## Enforcement and change semantics

The API is the authorization authority. Browser navigation is only a
projection and is never a permission boundary. Local sessions are revalidated
on each request; role and assignment changes are therefore reflected on the
next operation. Existing long-running work is not retroactively elevated;
subsequent dispatch and target/operation-policy checks use current access.
MCP target/environment policy, confirmations, and command admission remain
additional constraints for delegated operations and cannot be bypassed by a role.

### Metrics access

Use **Tenants → Edit Tenant → Metrics** to manage collection, retention and service watches. **Save metrics settings** requires `monitoring.manage` for that exact tenant and saves independently of the tenant profile. Profile changes use `tenant.admin` and the full tenant directory uses `identity.admin`.

Operators who lack the full directory can use the existing **Tenants** navigation to discover manageable tenants they can read through Monitoring. A manage-only operator with a known tenant ID can open the Metrics editor directly, for example at `/tenants?editTenant=42&tab=metrics`.

Reading retained history requires `monitoring.read`. The client telemetry dialog's **Live** tab requires `telemetry.read`. An operator with historical access alone opens the dialog on **History**. [Historical metrics](MONITORING.md#historical-metrics)

### Execution and delegated operations

Execution groups reuse tenant authority: `tenant.admin` manages groups;
`tenant.admin` or `job.manage` reads groups and permitted target-directory
previews. Group membership is not an execution grant. Job admission checks the
complete resolved set, and current per-node authority still applies when queued
work dispatches. A denied static member rejects the whole new admission;
dynamic discovery stays within the caller's visible inventory. Offline clients
retain their identities and receive explicit dispatch outcomes.

Delegated multi-node review binds all approved IDs, definition/plan digests,
inputs, execution settings and policy versions. Each agent must have a current
grant; a broad policy on another member cannot supply it. `MaxJobTargetCount`
and `MaxFanOut` bound a request's complete set. The optional
`MaxConcurrentJobTargets` separately bounds remaining active job-target
reservations, consumed atomically for the whole plan. Existing policies without
that optional constraint retain their existing fan-out semantics. A changed
group cannot widen an old confirmation. See [Jobs](JOBS.md) for immutable plans,
failure/cancellation behavior and owner acceptance.

Unresolved/Unknown parents retain their concurrency reservation; a lost response
does not establish that physical capacity is free. Group administration tooling
uses `tenant.admin`; job operators use the read-only `job-targets groups/group`
discovery path under `job.manage`, without gaining management authority.

Interactive instance administrators manage the policies themselves through current
application authority, not a self-granted MCP parent policy. Their policy changes
still require exact preview/confirmation, current authority, version checks and
immutable change audits. Scoped policy administrators retain bounded-parent
requirements. Credentials and service tokens cannot use this account-only path.

The instance-administration API is at `/api/v2/access`; its compact browser
editor is `/admin/access`. They provide the role catalog, local-account
listing, and assignment operations. The API is protected by an
instance-administrator check and deliberately has no provider callout:
local-user administration does not depend on Authentik or another IdP.

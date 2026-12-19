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

In **Admin → Access → Users → OIDC accounts**, search by name, username, email,
provider, issuer, subject or exact principal ID. Open **Identity details** to
verify or copy the issuer, subject and principal ID before assigning a role.
The directory shows the last sign-in when the provider supplies a validated
authentication time. Set `Authentication__Oidc__DisplayName` to label the
configured issuer. Credential admission can link an authorized administrator
directly to that principal.

For a validated access token with missing display claims, NetRatel can read
the configured issuer's HTTPS UserInfo endpoint and checks that the returned
subject matches the token. The provider must accept the access token for
UserInfo. The directory displays **OIDC profile unavailable** when it has no
validated name, username or email. The identity details remain available.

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

### Optional Remote Support permissions

These actions require an explicit tenant role assigned to the human operator, directly or through a tenant group. Match the role and assignment scopes to the Client. Instance administrator authority alone does not enable them. Removing the assignment or narrowing the Client scope revokes access. Keep the underlying mode, policy and Windows approval requirements.

| Permission | Additional authority required |
| --- | --- |
| `remote-support.paste` | Approved attended control with paste, enrolled managed desktop control, or authorized Windows sign-in |
| `remote-support.attended-voice` | Active attended view and a separate invitation accepted by that Windows user. Keyboard control is independent. |
| `remote-support.managed-microphone` | Eligible Windows sign-in and explicit opt-in on that connection |

Enable the corresponding [tenant setting](../deployment/CONFIGURATION.md#optional-text-and-voice-policy) under **Edit Tenant → Remote Support → Text paste and audio**. Each setting defaults to off. Keep service and integration credentials out of these roles.

### Managed desktop support

Grant a human operator `remote-support.access` and `remote-support.managed-desktop`
on the exact Client. Grant `remote-support.managed-desktop-control` separately
for keyboard and mouse. The customer-approved device enrollment also needs to
allow control. A trusted OIDC login with recent MFA is required. Enrollment and
renewal require an instance administrator with recent MFA, and account designation
requires a separate elevated administrator on the Windows Client. Integration,
MCP and service credentials cannot receive these managed desktop permissions.
[Managed desktop enrollment and emergency revocation](../deployment/CONFIGURATION.md#dedicated-managed-desktop-pilot)

`GET /api/v2/access/self/tenants` lists active tenant memberships independently
of tenant administration. The upgrade derives memberships from existing
positive tenant assignments linked to stable principals. Membership alone
provides tenant discovery. Resource operations still require authorized grants.

## Local account lifecycle

In **Admin → Access → Users**, use **Local accounts** for account status,
search, membership and lifecycle actions. Open **Create user** for activation
and invitation handoffs. Select the tenant scope for membership or the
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

Accounts created in the Web workspace require explicit authorization for
protected operations. When an existing account receives a restricted resource
grant, it also requires explicit authorization after that grant is removed.

### Roles, groups, effective access and audit

**Roles & permissions** lists protected roles, reusable instance templates and
roles owned by the selected tenant. Change a custom role in its owning scope.
The editor reloads the saved scope and revision and stages changes until
**Apply changes**. In **Review**, search permission changes by ID, label or
description. The review shows before and after resource selections and how
many direct or group assignments gain or lose access after applying their
saved limits.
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
the database contains restricted grants, restore a pre-upgrade backup to roll
back. The upgrade writes an explicit tenant-wide marker to existing roles and
assignments and retains their resource IDs and permissions. The prior schema
cannot enforce restrictions created after the upgrade.
The OIDC profile migration adds two nullable columns for preferred username
and last sign-in. Existing principals, assignments and issuer bindings remain
valid. Rolling back that migration drops the two profile fields. Back up the
identity database before upgrading.

### Set up a restricted vendor

1. In **Admin → Access → Users → Create user**, create and activate a local
   account. Give it membership in the intended tenant. Review its existing
   assignments first.
2. Under **Roles & permissions**, create a role owned by that tenant. Choose the
   individual actions. Typical read permissions are `client.read`,
   `sensor.read`, `sensor.history.read`, `monitoring.alert.read`,
   `monitoring.alert.history.read`, `metrics.history.read`, and
   `telemetry.read`. Add `monitoring.ack` only for staff who acknowledge
   alerts.
3. Open **Resource scope**. Choose **Selected** and pick the equipment, sensors
   and credential profiles approved for the vendor. Choose **None** for unused
   families or **All** for deliberate access to all resources of that family.
   An empty selection grants access to zero resources. Review the exact names,
   counts and assignment changes before applying the role changes.
4. In **Groups**, select a group in the same tenant. Use **Add member** and
   **Assign role**, then review the group in **Effective access**. A direct
   assignment can also carry the restriction.
5. Sign in as a synthetic vendor and exercise permitted and excluded objects
   before onboarding a live account. Confirm that removing the group membership
   or narrowing the role revokes the relevant access. Review the audit entry.

**Restrict assignment scope** captures a ceiling when a direct or group grant is created. The saved ceiling is limited to the role defaults at review time. Its effective scope is the intersection of that ceiling and the current role. A role expanded from three to thirteen clients still grants only the original three through a bounded assignment. Select the tenant, open the assignment under **Assignments** or **Groups**, choose **Edit scope**, review the effective selection and apply it. A stale role, assignment or group revision requires a fresh review.

**Follow role scope** is an explicit choice for a tenant-owned role with a resource scope. The grant follows reviewed role changes. A role expansion rechecks the authority of the administrator who approved each following grant. If that authority has changed, an authorized administrator must review the affected assignment again. Role narrowing applies to both modes. Upgrades preserve existing stored ceilings and default all existing assignments to restricted mode.

Dashboard presents the panels supported by current grants. Client counts use
`client.read`, alert counts use active alert permissions, and recent job runs
use the current tenant's job read authority. Grouped offline alerts count
visible members only. Sensor alerts require both alert and sensor access.
Tenant-wide rule, group and bypass administration retain their own
permissions. Search offers only authorized categories and applies the
current permissions again when each data source is queried.

Scoped alert history, sensor definition access and sensor history have
independent permissions. Scoped monitoring views omit identity, flow and
credential metadata outside the authorized object.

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

Reading retained history requires `metrics.history.read` on the selected
client or the existing tenant-wide `monitoring.read` permission. The client
telemetry dialog's **Live** tab requires `telemetry.read` on the client.
Open retained samples from **Monitoring → Metrics** or **Fleet → Telemetry →
History**. The Metrics picker lists only Clients authorized for retained
history. Fleet card telemetry uses the intersection of `client.read` and
`telemetry.read` on the same Client. Cards show disk utilization and used
capacity when those measurements are available.
[Historical metrics](MONITORING.md#historical-metrics)

### Execution and delegated operations

For a saved Windows desktop sign-in, follow the
[Managed Remote Access grant and profile review](../deployment/managed-windows-sign-in.md#review-existing-windows-credentials).
The approved Client, named profile and all four required permissions must
intersect on one assignment. Terminal use is independent.

For a scoped terminal, grant `terminal.access`, `execution.run-as`, and
`secret.use` together with the approved client and an explicitly selected
credential profile. The execution account picker shows the eligible profile
metadata. Open and account switching use the existing protected native shell
mechanism. Access requires a current credential mapping, and revocation is
rechecked on use and periodically during streaming. A scoped session requires
an approved account at launch and on continuation.

Remote Support V3 applies client scope to attended viewing, attended control,
and independently enrolled managed desktop. Step-up, local consent and
enrollment still apply. Managed Windows OS sign-in is outside this phase. The
scoped saved-account path covers the interactive terminal. Jobs, tasks, files,
managed graphical sign-in, and unsupported delegated execution require their
existing independent authority.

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


### Integration and terminal visibility

Admin shows System connections for effective integration managers. Tenant mapping and notification connector operations check the target tenant. Netclaw configuration uses tenant administration. Host setup approval requires instance administration. Under **Account security**, **My API and MCP credentials** opens the signed-in principal's credentials. The seeded Operator role does not include integration management.

A scoped Fleet terminal requires a compatible grant with terminal.access, execution.run-as and secret.use, an explicitly selected saved profile mapped for terminal use on the target platform, and an online client with a ready shell. Review the role, assignment ceiling and effective grant before changing a mapping. Choosing All credentials does not select an exact profile.

When a terminal reconnects, the API checks the stored handle against the
selected client and shell and rechecks the current account grant. An expired
sign-in prompts for authentication. An unavailable or superseded handle offers
**Start new terminal** and opens the approved account picker. A denied
reattachment also requires a deliberate fresh launch with current client and
account permissions. Existing live attachments keep their own browser lease.

Grant `file.read` on the exact client to browse in Basic or Full Explorer.
Write and delete grants are independent. Review the effective grant at the
client level when checking the Fleet folder or disk action.
[Remote file explorer](remote-file-explorer.md)


Monitoring **Unknown** describes a series whose state is undetermined. The active occurrence count tracks opened occurrences that have not ended. Acknowledging an active occurrence records the acknowledgement and leaves it active. Use the same tenant, resource selection and observation time when comparing dashboard totals and alert history.

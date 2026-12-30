# Configuration and authentication

- [Choose login method](#choose-login-method)
- [Enable local login on an existing SSO instance](#enable-local-login-on-an-existing-sso-instance)
- [Required persistent state](#required-persistent-state)

## Choose login method

| Application key | Container environment | Supplied Compose `.env` input | Services | Values and behavior |
| --- | --- | --- | --- | --- |
| `Authentication:Mode` | `Authentication__Mode` | `NETRATEL_AUTHENTICATION_MODE` | **API and Web** | `Local`: password; `Oidc`: SSO; `Hybrid`: both; `Auto` (default): OIDC when supported OIDC/compatibility configuration or client-secret variables are present, otherwise Local. `Auto` does not enable both. |

The supplied source/image Compose recipes map the `.env` input to the application
variable. A custom Compose stack needs the `Authentication__Mode` entry itself;
setting `NETRATEL_AUTHENTICATION_MODE` alone has no effect without that mapping.
OIDC and Hybrid also require complete [OIDC configuration](#interactive-browser-authentication).

## Enable local login on an existing SSO instance

In the deployment terminal on the Docker host, preserve the existing Compose
configuration and add this environment entry to **both** services:

```yaml
services:
  api:
    environment:
      Authentication__Mode: Hybrid
  web:
    environment:
      Authentication__Mode: Hybrid
```

For a supplied source/image recipe, edit its `.env` instead:

```dotenv
NETRATEL_AUTHENTICATION_MODE=Hybrid
```

From that stack's directory, use the same `--env-file`, `-f` files and project
options used to deploy it, then recreate both services. For the supplied image bundle:

```sh
docker compose --env-file .env -f compose.images.yaml up -d --force-recreate api web
```

A restart alone does not apply changed Compose environment values. Docker Engine
and Compose v2 installation prerequisites are in [self-hosting](SELF_HOSTING.md).
Open `/login` in a fresh browser session: **email/password and SSO sign-in** should
both be visible.

Account creation, activation/password setup, role assignment and enabling the
login method are separate steps. Follow [first-run and account administration](FIRST_RUN_SETUP.md)
for the first three; the mode above controls the available sign-in methods.

| Symptom | Check |
| --- | --- |
| Local user exists but no password form | Check API and Web authentication mode; use `Hybrid` for both methods, then recreate both containers. |
| Password form appears but access is denied | Check account activation, password and assigned roles in account administration. |

Advanced deployment and operational settings follow.


NetRatel reads standard .NET configuration providers. Use environment
variables, a deployment secret mechanism, or mounted configuration files for
instance-specific values. The repository examples use reserved placeholders and
are not a usable production configuration.

The running [API reference](../contracts/API_REFERENCE.md) identifies the credential scheme
accepted by each operation; it is a contract viewer, not a secret store.

## Native Client configuration precedence

The Client reads configuration in this order, from lowest to highest
precedence:

1. Packaged `appsettings.json` and optional `appsettings.{Environment}.json`.
2. The installed `clientsettings.json` written by an older supported package.
3. Explicit deployment values from `NetRatelCLIENT__...` service variables or
   ordinary `Client__...` environment variables.
4. Explicit command-line values such as `--api`, `--tenant`, and
   `--enrollment-code`.

The packaged files are defaults, not deployment choices. An ordinary restart
therefore keeps a valid installed URL, tenant, identity, and non-default
behavior when a new package contains placeholder defaults. Service/environment
values remain authoritative when an operator intentionally changes the
deployment, and command-line values remain the highest-precedence one-shot
selection. Enrollment credentials and the installation identity are persisted
separately; changing a package or repairing its updater does not silently
reset them.

For the Client, an absent or empty `Gateway:Endpoint` uses the effective
`Client:ApiBaseUrl` after the precedence above for existing/manual configurations.
New public installer links require both addresses explicitly. A split-host deployment can set an explicit HTTPS gateway
override through `NetRatelCLIENT__Gateway__Endpoint` (or
`Gateway__Endpoint`) or the command line (`--Gateway:Endpoint=https://...`).
Generated public Windows, systemd, and launchd installers persist both the API
URL and the explicit gateway endpoint in installed settings and service environment.
Seed/legacy installers with an omitted gateway preserve an existing explicit gateway. If an operator intentionally changes the instance URL,
verify the tenant and issuer/origin contract before restarting the service and
retain the existing identity unless a deliberate identity reset is required.
Existing systemd `EnvironmentFile=` entries remain explicit deployment
overrides and keep their precedence over the generated unit value; update the
referenced file too when repointing such an installation. Installer rewrites
preserve those directives without editing the referenced files.

The API image also installs `libgssapi-krb5-2` before dropping to its non-root
runtime user. The release image gate first loads `libgssapi_krb5.so.2` as UID
1654 and then runs the API assembly's negotiated-authentication smoke path.
The latter may report `UnknownCredentials` in a credentialless disposable
container: that result means the native GSSAPI path was reached; missing
libraries, unsupported negotiation, and unexpected status codes fail the gate.

## Required persistent state

- PostgreSQL is the only supported application and identity database.
  `Database__Provider` may be omitted or set to `PostgreSql`/`postgres`.
  Explicit `Sqlite` and unknown values fail before application state is
  created. `ConnectionStrings__NetRatelDb` takes deterministic precedence
  over the compatibility `ConnectionStrings__Default` alias.
- `DataProtection__KeysDirectory` is a persistent writable path for API key
  material. Web uses `NetRatel_KEYS_DIR` when supplied, otherwise its
  `DataProtection:KeysDirectory` value.
- Client artifacts and application storage must be mounted outside an
  ephemeral container filesystem when those capabilities are enabled.
- `AgentAuth:PrivateKeyPath` points to a deployment-supplied ES256 private key
  used only for native-agent token issuance. Mount it read-only and keep it out
  of the repository and ordinary application data volume. Generate a distinct
  key for each instance through your approved secret-management process. When
  this setting is absent, the API preserves the deployed signing-key file
  fallback at `/app/storage/keys/spacetime-es256-private.pem` for existing
  instances; it is a file-location compatibility rule, not a runtime selector.

Back up PostgreSQL and persistent key/artifact volumes on the same recovery
schedule. Restrict access to the Data Protection key ring separately from the
database and database backups. Replacing the key ring invalidates cookies and
protected state.

### PostgreSQL API connection budget

To enable a shared per-process pool, set these keys on every participating API replica:

| Configuration key | Meaning |
| --- | --- |
| `Database:ConnectionBudget:MaxPoolSize` | Maximum pooled connections per API process. An explicit lower maximum in the connection string takes precedence. The effective minimum is seven, which leaves four operation slots after the three notification listeners. |
| `Database:ConnectionBudget:MaxSimultaneousApiProcesses` | Peak API process count, including overlapping old and new replicas during a rolling deployment. |
| `Database:ConnectionBudget:AggregateApiSlots` | Server connection allowance allocated to those API processes after excluding migration, other clients and operator headroom. |
| `Database:ConnectionBudget:ReplicaApplicationName` | Distinct nonsecret PostgreSQL application label for each API instance. |

Translate `:` to `__` for environment variables. Startup checks that `(effective pooled maximum + 1) × MaxSimultaneousApiProcesses` fits `AggregateApiSlots`. The extra slot covers the Netclaw advisory-lock owner, which keeps its dedicated unpooled connection. All three notification listeners and both EF contexts share the same pool. The replica label sets PostgreSQL `Application Name`. An existing positive keepalive interval and the other connection settings, including Npgsql `Timeout` for connection acquisition, are preserved. Without a positive keepalive the shared pool uses 15 seconds. The budget requires a single PostgreSQL host with pooling enabled and multiplexing disabled. Omit the section to retain legacy connection behavior.

Measure the real server capacity and inventory, monitoring, control and startup traffic before choosing limits. Budget independent migration processes and any API replicas still running unbounded settings separately. PostgreSQL's superuser-reserved connections protect administrative headroom only when application traffic is non-superuser. The API captures its database settings at startup. Roll out changes with a verified restart plan for mixed old and new processes, even if they share the same server.

### General secrets and event delivery

Apply the database migrations before starting the updated API. During an
upgrade, stop older API instances before starting the new version. The updated
API protects any existing general secret values with its persistent Data
Protection key ring in a transaction before it serves requests. Retain that
key ring for restores. Rotate any values that were present in plaintext backups.

Grant `secret.reveal` for scoped secret reads and `secret.manage` for scoped
writes. Mutation responses contain record metadata. Assign
`event-delivery.manage` as an instance permission for retrying or disabling
visible events. Existing audit-read and secret-reveal grants do not confer
mutation access.

### File gateway roots

Signed-in local and OIDC accounts use their effective tenant/client file RBAC
for Basic and Full Explorer. The gateway admits the selected native volume
and the client enforces filesystem permissions, protected paths and link/root
safety checks. No server folder allowlist is required for interactive accounts.
Open the folder menu and select Basic or Full to browse the client's volumes.
The Web and API services use the shared authentication key ring from the
standard deployment to verify OIDC Web session credentials.

For MCP and other noninteractive credential callers, set
`NetRatel:FileGateway:AllowedRoots` on the API to the absolute directories
that may be shared by the native clients. For example, set
`NetRatel__FileGateway__AllowedRoots__0=/srv/shared-reports` in the API
container environment. An empty list denies those constrained operations;
reviewed MCP grants can narrow this scope further. Do not widen the setting
to enable ordinary interactive browsing. The native client must still
advertise protected-path support.

### Attended Windows Remote Support

Deploy matching API, Web and Windows x64 Client releases and apply the bundled
database migration. From beta.28 onward, Remote Support uses saved tenant and
device settings. Existing canary environment entries no longer set the policy
or viewer URL and can be removed. The migration starts each tenant with Remote
Support disabled until an instance administrator configures it.

1. Confirm **Admin → Branding → Site URL** uses the public HTTPS URL operators
   use to open NetRatel. The standard HTTPS Compose install supplies this URL.
2. Open **Tenants → Edit tenant → Remote Support** as an instance administrator.
   Choose **All devices · View only** or **All devices · View and request control**
   to apply that access to every eligible device in the tenant. The beta.28
   policy continues to use saved device restrictions until an administrator
   chooses a new scope.
3. For a limited rollout, choose **Selected devices only**. Pick **View only**
   or **View and request control**, select the approved devices by name in the
   node picker, and edit the selection as needed.
4. Set **Maximum support session** and **Consent timeout** if the defaults of
   30 minutes and 120 seconds need adjusting. Choose **Save Remote Support
   settings** and wait for the Windows Client's support connection and session
   inventory in Fleet.

When Fleet reports a disabled policy, an instance administrator can open
**Remote Support settings** in the device's support dialog. The editor shows the
device's effective access and checks readiness after each save.

Use one API replica by default, one viewer per session and an unlocked, connected Windows
desktop. Tenant limits apply to new sessions, with a 1–30 minute maximum and
a consent timeout of at least 10 seconds that fits within that session. The
viewer transport has up to 60 seconds to recover. Setting **Tenant access** or
**Device access** to **Disabled** revokes affected active views. Choosing
**View only** ends active control while keeping approved viewing available.

Use the existing enrolled gRPC HTTPS route under `/netratel.gateway.v1.`.
Route the browser's `/remote-support/v3/` requests to NetRatel.Web on the same
public HTTPS host and allow WebSocket upgrades on that path. The shipped HTTPS
ingress routes this path to Web through its default rule. For custom path rules,
use the same Web service that receives the Fleet page and its Blazor connection.
Web forwards the viewer to the private API over HTTP/1.1. Apply the existing
[forwarded-header trust settings](#reverse-proxy-trust) on Web. For viewer upgrades,
Web accepts `X-Forwarded-Proto: wss` from a trusted TLS proxy. The API validates
the viewer's exact configured origin and one-use ticket. Keep the API backends
and their h2c listener on the private proxy network.

Follow the [Windows Client setup](../client/CLIENT.md#attended-windows-support).
Open the headset icon on the online Client card or grid row and leave **Access
mode** set to **Attended support**. Select the Windows session, enter a reason
and choose **Request view**. The browser connects its
viewer before Windows receives the consent request. On the selected Windows
desktop, choose **Allow viewing**. Verify the first frame and changes on the
desktop. Choose **Stop sharing** in the Windows indicator and verify the browser
clears the image and reports that sharing ended. Repeat with **Deny** and with a
request left unanswered until the consent countdown ends.

For a viewer connection failure, in the browser's Network panel open the
`/remote-support/v3/` WebSocket request and check its HTTP status. A successful
HTTP/1.1 upgrade returns 101. An extended HTTP/2 WebSocket returns 200.
HTTP 426 from Web means the request reached the viewer without an upgrade.
For HTTP 401 or 403, check the signed-in operator, the public origin and
forwarded-header trust. Web logs upstream upgrade failures with the HTTP status.

Switch tabs during consent and after rendering. Minimise the browser, use a
screenshot tool and enter and leave fullscreen. Return and verify a fresh frame
of the same authorised session. Interrupt the viewer connection briefly, then
verify it reconnects within the grace period. Repeat after reloading the tab.
After grace expiry, local Stop, Windows logoff or a target change, start a new
request and obtain fresh consent.

The viewer reports FPS and throughput for the latest browser sampling interval.
Frame age measures time since the latest browser render. Render ACK time covers
delivery, browser decode and paint, and the return acknowledgement. Capture and
transport time covers the round trip between the relay and Client, including
capture and JPEG encoding. Record measurements and any failed or unrun scenario
with the exact released artifact identity. [Acceptance tracker](https://github.com/BostonTechnologies/netratel/issues/913)

Matching Web, API and Client versions expose **Streaming quality** in the viewer
toolbar. **Automatic** changes the capture size, JPEG quality and pacing based
on recent frame bytes and acknowledgements. **Low bandwidth**, **Balanced**
and **High clarity** hold the selected profile. The viewer still receives
independent JPEG frames, with periodic fresh render acknowledgements when
identical frames are skipped.

The relay admits up to two active support sessions per tenant and eight overall.
PostgreSQL applies these limits across concurrent requests. A capacity refusal
leaves existing sessions active and releases the requesting operator to try again.

For an online Client with an unavailable support control connection, correlate
the browser session reference with Web and API logs. Look for a Client control
transport end, a new gateway admission and fresh Windows inventory. Exercise at
least 20 sequential sessions without restarting the Client service. Include
immediate reopening, cancellation during consent and preparation, local denial,
local Stop, a helper crash and a forced control stream failure. Verify that
presence, jobs, terminal and file operations continue and that Windows reclaims
the helper after each session. [Remote Support V3 epic](https://github.com/BostonTechnologies/netratel/issues/902)

#### Optional text and voice policy

Apply the release migrations and upgrade all API replicas and Web before editing these settings. An instance administrator can open **Tenants → Edit Tenant → Remote Support → Text paste and audio**. Choose **On** or **Off** for each feature, then select **Save Remote Support settings**. Verify your identity when prompted for managed changes. Reopen the tenant to check the saved choices. No environment changes or restart are needed.

| Mode | Tenant settings |
| --- | --- |
| Attended support | Text paste, two-way voice |
| Windows sign-in | Text paste, microphone redirection |
| Managed desktop | Text paste |

Each saved choice applies only to this tenant and takes precedence over server configuration. **Server default** restores inheritance for that feature and displays the current default. Without a configured default the feature is off. Existing tenants inherit on upgrade. Device and tenant restrictions, approval, control enrollment, recent authentication and [explicit human role grants](../operations/rbac.md#optional-remote-support-permissions) still apply.

The existing tenant Remote Support settings API returns the overrides in `extensions` and the server defaults in `extensionDefaults`. Omit `extensions` on PUT to preserve them. To replace them, send the complete object with the current `expectedTenantVersion`, mode and expected mode. A missing or null field inside the object restores inheritance for that field.

Optionally set server defaults in the API environment. Use the same values on every replica, replace `42` with the tenant ID and restart the replicas after environment changes. These examples show all supported keys.

~~~dotenv
RemoteSupport__Extensions__42__Attended__Paste=true
RemoteSupport__Extensions__42__ManagedDesktop__Paste=true
RemoteSupport__Extensions__42__ManagedWindowsSignIn__Paste=true
RemoteSupport__Extensions__42__Attended__Voice=true
RemoteSupport__Extensions__42__ManagedWindowsSignIn__Microphone=true
~~~

No microphone setting exists for an attached managed desktop. For immediate shutdown, end the affected session in Support sessions, set the feature to **Off**, save and remove the extension grant. See the [lab gates and rollback procedure](../operations/remote-support-input-and-voice.md).

#### Session administration and monitoring

Open the tenant's **Remote Support** settings and choose **Support sessions**.
Search the active inventory or the terminal history by session or Client ID.
Choose **End session** and confirm to revoke the view and control grant.
The operation requires human `remote-support.access` and tenant administration
in the selected tenant. A tenant administrator can also use the documented
session endpoints in the Remote Support group of the API reference. Those
endpoints support state and time filters. Local account mutations require the
same account-request header as other interactive Remote Support mutations.

Terminal history covers 30 days. The API periodically clears expired request
text and Windows/login/connection bindings from terminal session records.
It retains durable session summaries and audit events. The tenant inventory
contains lifecycle metadata, with no request text, logon fingerprint, grants,
image bytes or input contents. Correlate protected browser, API and Client
diagnostics locally using the session reference and, for control, the grant
reference. Share the redacted Client export, case timestamps and safe reason
codes through the approved support channel.

Use the `NetRatel` meter in the deployed OpenTelemetry collector. The
`netratel.remote_support.v3.` instruments use bounded stage, plane,
action and outcome labels. Compare the following with the deployment's
idle and active baselines by replica.

| Signal | Investigation |
| --- | --- |
| `active_views`, `active_replica_forwards`, and `admission` capacity refusals | Inspect concurrent views, media and priority budgets and the tenant and instance limits alongside process CPU, memory and open descriptor counts. Sustained priority refusal while media is busy warrants a separate relay and capacity review. |
| `render_credits`, `abandoned_frames`, `capture_roundtrip`, `render_roundtrip` and `first_render` | Compare issued and rendered credits with duplicate suppression and background abandonment. Sustained p95 first-render above five seconds after consent with the helper ready warrants checks of Client capture, WAN and browser paint. |
| `input_outcomes` and `input_roundtrip` | Compare successful native insertions, no-ops and refusals. Check focus/render age for stale frames and target logon/desktop/integrity for native refusals. Activation and heartbeat acknowledgements are separate. Measure application response using the fixture. |
| `route_changes` and relay peer-unavailable refusals | Correlate renewal failures and replacement acquisitions with private peer TLS, PostgreSQL reachability and Client admission. Verify fresh consent and frame after owner replacement. |

#### Native Windows input acceptance

Use a disposable Windows target with the installed Client and a separate
operator device on the intended HTTPS ingress. Record the exact artifact
digest, Windows edition/build and console or RDP session. Obtain both scripts
from the source tag under `tools/testing`. From the directory containing the
scripts, run this in Windows PowerShell on the approved local desktop.

```powershell
powershell.exe -NoProfile -File .\remote-support-input-fixture.ps1
```

Use a separate evidence file for each case, including every recovery and
immediate reopen. Both paths below are relative to the script directory.

```powershell
.\remote-support-input-fixture.ps1 -CaseId cycle-05-immediate -EvidencePath .\cycle-05-input.jsonl
```

The evidence records application counters, focus, elevated state and held
state. A single key or button press also changes the fixture background, which
gives the operator a visible end point for input-to-render timing.

The fixture counts input delivered to its window and displays held state for
one test key and mouse button. Use it for ordinary clicks, drags, scrolls and
keystrokes across the four quality profiles and browser resizing. Repeat with
a separately launched elevated fixture. Complete any UAC prompts locally.
Record actual application behavior alongside the viewer's counts for events
sent, acknowledged, accepted by Windows or handled as no-ops. Windows can
acknowledge insertion into its input stream before an application reacts.

| Scenario | Procedure and expected observation |
| --- | --- |
| Local physical priority | Keep the viewer focused on the independent operator device. On the target's physical keyboard and mouse, try a key press, button press and wheel in separate active grants. Each qualifying event should stop control in that grant. Ordinary pointer motion and physical activity while paused leave approval available. Repeat the remote test after the stop and verify no additional event reaches the fixture. Record RDP-originated input separately. |
| Local Stop | Choose **Stop control** during active control and after pausing. Confirm the viewer reports the local stop and requires a new control grant. Repeat with **Stop sharing** and verify the old view ends. Request a fresh view and exercise actual input. |
| Held input | Hold one key or mouse button in the fixture, then blur the viewer, disconnect control transport or Stop. Confirm the held indicator clears and no queued input replays when control returns. Repeat for forced helper termination in the disposable lab. Record any unconfirmed release separately. |
| Desktop and logon | Trigger UAC during view-only, active control and paused control. Repeat with lock/unlock, RDP disconnect/reconnect and sign-out/new sign-in. Verify protected desktop unavailability, old route closure, fresh frame and usable ordinary input after recovery. A changed Windows logon requires a new request. |
| Authorization | Attempt expired and revoked control grants and replay an old attachment in the test harness. Confirm no fixture event, no inherited approval and no stale replay. For an enrolled dedicated desktop, test the approved account, a wrong logon, expiry, emergency revocation, separate view/control permissions and local Stop. |
| Recovery cycles | Run 20 installed sessions with at least five immediate reopens. Start the next request as soon as the previous view closes on those cycles. Include local denial, operator End, Local Stop, helper termination and isolated control-gateway transport loss while presence stays online. For each resumed view, record a fresh click and key press in the fixture. During the interruption, run an ordinary job, open a terminal and list files on the same Client. Record each outcome separately. |

For each recovery cycle record the service PID, the number of matching
`--remote-support-v3-helper` processes, and whether both
`NetRatelSupportV3-*` named pipes for that view were reclaimed. In a separate
administrative Windows PowerShell terminal, use `Get-CimInstance Win32_Process`
to identify the helper PIDs and sample `Get-Process -Id <pid>` for
`Handles,PrivateMemorySize64,WorkingSet64,CPU`. Enumerate the Windows
`\\.\pipe\` namespace with `Get-ChildItem -LiteralPath '\\.\pipe\'` when the
host and PowerShell version support it. Record baseline, active view and
post-close samples with timestamps. Calculate CPU from the change in CPU seconds
over the elapsed interval and compare post-close memory and handle trends across
cycles. Use PASS, FAIL or NOT RUN for each scenario. Keep the fixture counts
and resource measurements separate from synthetic transport acknowledgements.

From an elevated Windows PowerShell terminal in the same script directory,
run the measurement script before the case, during the fault and after
cleanup. Give each stage its own output path. Supply the local Windows
archive and the digest from its published `SHA256SUMS`.

```powershell
.\measure-remote-support-windows.ps1 -CaseId cycle-05-immediate -Stage baseline `
    -Samples 5 -OutputPath .\cycle-05-baseline.json `
    -ArchivePath 'D:\Lab\netratel-client-win-x64.zip' -ExpectedArchiveSha256 $archiveSha256
```

Repeat with `active`, `interrupted` and `reclaimed`. Compare the service PID
and its start time, helper and pipe counts, and changes in cumulative CPU
seconds. `archiveMatch` confirms that the running executable matches the
verified archive. Record a missing pipe counter as unavailable.

To capture successful per-grant summaries, set the Client logging override
for `NetRatel.Client.RemoteSupport` to Information in the lab before starting
the cycles. Use the control grant shown in the viewer details to correlate the
browser with the API and the protected Client log locally. An authorized
administrator can export allowlisted metadata from the installed service log
using a separate elevated Windows PowerShell terminal.

```powershell
.\export-remote-support-diagnostics.ps1 -LogPath 'C:\path\to\service.log' -MaxRecords 100 |
    Set-Content -Encoding UTF8 .\remote-support-diagnostics.json
```

The exporter assigns report-local aliases to session and grant IDs. Keep the
original service log protected and share the JSON through the approved support
channel. Use `-SessionId` and optionally `-ControllerId` to isolate the exact
case before sharing. Record whether the target was a console or RDP logon and
which actions were physical at the target or performed on the operator device.
[Native acceptance tracker](https://github.com/BostonTechnologies/netratel/issues/913)

#### Native mixed-display acceptance

Use the same installed attended setup and run the input fixture on the target.
Arrange a second monitor left of or above the primary with a different
resolution and scaling setting. Include a portrait rotation. The local view
prompt shows the number of displays covered by consent. The viewer's
**Display** selector shows each available approved display and its physical
resolution. Older Clients and dedicated enrollments that allow only the primary
display use primary-display viewing.

| Scenario | Procedure and expected observation |
| --- | --- |
| Selection and coordinates | Place the fixture near the corners and centre of each monitor. Switch displays and check all four quality profiles and fit/zoom modes, including immersive fullscreen. Confirm clicks, drag release, wheel and keyboard input reach the intended fixture after the new frame paints and control resumes. Compare the fixture counters with the viewer diagnostics. |
| Topology changes | During an active view, rotate or resize the selected display and change its DPI. Confirm the same display remains selected and old coordinates have no effect. Unplug the active secondary display. The view should fall back to the approved primary and require a fresh render. Reconnect the original display and check that its ID is unchanged in the same view. |
| Consent boundary | Attach a different monitor after approval and confirm it stays out of the list. Remove the selected display with no approved primary available and verify the view closes. Request fresh consent to include newly connected displays. |
| Held input and stall | Hold a test button or key while switching displays or hotplugging the active display. Check held-state release on the target. During a stalled or backgrounded render, check that no input reaches the target until a fresh frame is acknowledged. Request control again if a topology change ended the grant. |

Record PASS, FAIL or NOT RUN per case with the installed artifact digest,
Windows build, console/RDP mode, monitor arrangement, scaling, rotation, profile
and frame/acknowledgement timings. Run static, scrolling and video workloads
with the same fixture and collect render FPS, capture time, bandwidth and Client
CPU and memory. Share sanitized measurements and the administrative diagnostic
export. [Display topology issue](https://github.com/BostonTechnologies/netratel/issues/1015)

### Upgrade from Remote Support V2

Upgrade Web, API and the Windows Client together. Older Clients can retain
presence, jobs, terminal and file access. Install a V3-capable Windows Client
before enabling attended support in the tenant editor. The legacy HTTP surface
returns HTTP 410 with `remote_support_upgrade_required`. V2 streaming gRPC
services are unsupported.

Remove the obsolete `RemoteSupport:Ice` and `RemoteSupport:Handover` deployment settings.
The installed Client retires its own `NETRATEL_REMOTE_DESKTOP_POC_ENABLED`
service override, legacy helper startup entries and WebRTC firewall rules tied
to the installed Client executable. Review and retire any external
Coturn service or credentials through your deployment's change process.
Historical session and audit rows stay in PostgreSQL.

For rollback, disable Remote Support for the relevant tenants and devices.
Clear the legacy POC environment override before starting the older Client.
Use the previous completed release's digest-pinned images, retain the additive
database migrations and follow the established Client rollback process.

#### Installed Windows migration acceptance

Use disposable Windows snapshots, an isolated tenant and separate approved
Web/API installations. Retrieve the actual Windows x64 archives and
`SHA256SUMS` from beta.29, beta.30, the latest completed baseline and the
candidate. Verify each downloaded archive and record its release, source,
digest and Windows edition/build. Install from the generated enrollment
installer or approved update workflow. For the local archive repair path,
follow the [verified Windows archive procedure](../client/CLIENT.md#recover-an-enrolled-windows-client-from-a-verified-archive).

From elevated Windows PowerShell and the matching source tree's
`tools/testing` directory, use the inventory script before and after each
upgrade, repeated start, rollback and uninstall. Start a clean evidence file
for each case. The output lists owned legacy resource counts and service
measurements.

```powershell
.\inspect-remote-support-migration.ps1 -Phase legacy -OutputPath .\before-upgrade.json
.\inspect-remote-support-migration.ps1 -Phase upgraded -OutputPath .\after-upgrade.json
```

| Case | Installed acceptance |
| --- | --- |
| Fresh installation | Enroll the candidate on a pristine image. Verify normal presence, terminal, file listing and a benign job. With support enabled only for the test device, exercise view, real input and End. Record that no legacy task, Run value, launcher, process, owned firewall rule or service override appears. |
| Published upgrade | Start from a separate installed snapshot for each actual beta.29, beta.30 and latest baseline archive. Capture the legacy inventory, upgrade with the normal approval workflow, and compare service identity, enrollment, cleanup and the historical audit. Restart once more and verify cleanup is idempotent. An old snapshot with no legacy resources cannot establish their reclamation. |
| Mixed versions | Test old Client with candidate API/Web and candidate Client with the latest baseline API/Web on separate snapshots. Record expected availability and exact readiness reason. Run the independent Client capabilities in each direction. Check that retired routes still report the supported upgrade requirement. |
| Uninstall and rollback | Uninstall only the disposable Client using [Client offboarding](../client/CLIENT.md#native-uninstall-eligibility-and-acceptance) and verify service and helper removal plus retained server audit. In a separate snapshot, disable Remote Support and use the installed rollback path with the verified prior archive. Verify enrollment continuity, independent capabilities and the disabled legacy POC. |
| Resource comparison | Record the launch request time and first authenticated presence, then take two idle samples at least 60 seconds apart for every baseline and candidate. Compare startup elapsed time, working set and the difference in CPU seconds. After a support session check that helpers and pipes return to baseline. |

Record PASS, FAIL or NOT RUN per installed artifact and case. Preserve database
migrations and historical audit entries across the exercise. Use the deployment's
separate change process for external services and secrets.
[Migration acceptance issue](https://github.com/BostonTechnologies/netratel/issues/1024)

### Attended keyboard and mouse control

On a tenant and device set to **View and request control**, use an existing
instance administrator or a human operator with `remote-support.access` and
`remote-support.control` for that tenant. Other operators can use an assigned
role created through [Access administration](../operations/rbac.md).

Start an approved view in Fleet and wait for a live frame. Choose
**Request control** and have the Windows user choose **Allow control**.
Return focus to the viewer. Input activates after a fresh frame and the Client's
activation acknowledgement. The viewer shows **Input ready** until the first
keyboard or mouse event receives an acknowledgement. Open **Diagnostics** to
see browser event counts, hit-testing and geometry exclusions, events sent and
acknowledged, and the age of the last real input acknowledgement. Confirm the
application responds on the Windows desktop. Moving focus away pauses input and releases held keys
and buttons. Return to the viewer and wait for a new render to resume within
the original approval, which lasts up to five minutes. **Release control** or
Windows **Stop control** ends the approval. **Stop sharing** ends the session.

Control uses the remote primary display and Windows keyboard layout. Windows
input takes priority while control is active. An input connection failure, a
change of route or desktop, revoked access or expiry requires a new approval.
Start a retest in an ordinary app such as Notepad. Hold a key and drag while
switching focus, then verify that only fresh input is sent after returning.
Test installed-service cleanup separately. A forcibly killed helper cannot
release keys or buttons it injected before termination.

If the button is disabled or approval fails, record the control status,
session reference and matching API, Web and Windows Client versions. Verify
that the shared HTTPS ingress routes both viewer WebSocket paths to Web
and the gateway service namespace to API.

### Retest local Stop and input on an installed Windows Client

Use an isolated enrolled Windows device, its installed Client service and
matching Web and API releases. Open Notepad in the authorized desktop.

1. Request a view and choose **Deny** once. Immediately reopen, allow viewing
   and verify live changes. Repeat with local **Stop sharing** before
   requesting control.
2. Allow viewing and separately allow control. Click in Notepad, type synthetic
   text and verify the caret, text and clicks on that desktop. Check the
   acknowledgement count and age. Repeat while changing all four quality
   profiles and using **Fit**, **Actual size** and **Immersive fullscreen**.
3. Switch focus out and verify the paused state. Return, wait for a fresh frame
   and check typing and clicking again. Repeat after stopping sharing once
   while input is active and once while it is paused. Close the browser dialog
   and immediately request another session after each Stop. Verify actual
   input after each successful reconnect.
4. Run at least 20 installed service cycles. On the isolated device include
   one helper termination and one forced control transport interruption.
   Verify gateway readmission, fresh inventory, no leftover helper or held
   input, and working presence, jobs, terminal and files without restarting
   the Client service.
5. If a cycle fails, record the UTC time, session reference, route and presence
   connection or epoch before restarting anything. Compare Client helper exit
   and cleanup, local Stop report, API lifecycle disposition, gateway
   registration, and browser input diagnostics. Share only codes, identifiers,
   counts and timings from the test. Keep typed text, coordinates, screens and
   credentials out of the report.

### Managed access availability

[Managed Remote Access](managed-windows-sign-in.md) uses browser RDP with
manual Windows authentication or an authorized Keystore profile. Enable it
centrally for approved Clients. The dedicated desktop pilot below is separate
and requires an already signed-in account.

### Dedicated managed desktop pilot

Enable the pilot only after the installed Windows checks in
[#913](https://github.com/BostonTechnologies/netratel/issues/913). With customer
approval, use an elevated PowerShell window in the installed Client version
directory on the designated Windows workstation. Designate its dedicated local
or domain account by name or SID.

```powershell
.\NetRatel.Client.exe --managed-desktop-account 'DISPLAY-PC\CctvDisplay'
```

The setting is saved with the protected Windows service configuration. The
Client updates its Remote Support connection and publishes eligibility for
matching logons. Managed access requires both the saved designation and the
enrollment below. Verify the saved SID from the same elevated PowerShell window
and compare it with the designated account's `whoami /user` output.

```powershell
Get-ItemPropertyValue -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\NetRatel.Client' -Name ManagedDesktopAccountSid
```

To remove the Windows designation, run
`.\NetRatel.Client.exe --managed-desktop-account --clear` from the same elevated
PowerShell window.

Sign in to the designated Windows account on the normal desktop. In Fleet, open
**Remote Support → Open Remote Support settings → Managed desktop enrollment**
for that Client. Sign in to NetRatel as an instance administrator through OIDC
with recent MFA. Select the approved active Windows logon, enter the customer
approval record reference, and select an expiry up to seven days. Enable keyboard
and mouse and additional displays only when the customer approves those scopes.
Save the enrollment and verify its expiration and approval reference in the same
panel. Keep credentials out of the approval reference and support reason.

The approval is bound to the tenant, enrolled Client ID and designated Windows
account SID. While it is current, a normal sign-in by the same account after a
reboot permits a new request with a fresh grant. A different account, disabled
Client, signed-out Client, or ambiguous matching logons blocks admission. The
administrator must approve any replacement account. Older logon-bound approvals
require a fresh enrollment with an account-aware Client, Web and API for reboot
continuity.

Review or renew a current approval from the same panel. Renewal records a fresh
revision and ends sessions on the previous revision. Choose **Revoke enrollment**
to end associated managed access and prevent new grants. In an emergency, an
elevated administrator on the device can also clear the Windows account
designation. Use both steps when retiring a dedicated device. After rollback to
a Client without account enrollment support, approve the current logon again
before attempting managed access with the older Client and API.

An operator needs exact-Client `remote-support.access`, plus
`remote-support.managed-desktop` for viewing and
`remote-support.managed-desktop-control` for keyboard and mouse, and the
enrollment must allow control. The trusted OIDC identity must have the
`mfa` authentication method and an `auth_time` within the last five minutes.
Choose **Reauthenticate with MFA** if Fleet asks for a fresh identity-provider
sign-in. Complete MFA and reopen Remote Support for the same Client. Choose
**Managed desktop** and enter the support reason. The helper
shows the managed sharing indicator with local Stop before capturing. Opening
or renewing the view checks the current enrolled logon and active operator.
Windows secure desktop remains outside this mode. Managed grants last up to
five minutes and end sooner on enrollment expiry, loss of current MFA or
authorization, or a changed logon. Use **End remote support** to release the
reservation or the local **Stop** control to end sharing on the workstation.

This mode uses an existing interactive logon on an enrolled dedicated
workstation. Managed sign-in after reboot requires a separately authorized
Windows session provider. [Managed desktop pilot](https://github.com/BostonTechnologies/netratel/issues/1022) ·
[Managed Windows sign-in](https://github.com/BostonTechnologies/netratel/issues/969)

### Managed access owner-lab acceptance

Use the disposable Proxmox replicas and synthetic roles, accounts and clients.
Record the exact Web, API and Windows Client source or artifact alongside the
Windows edition and build. Take lab snapshots before changing Windows policy.
Pin the operator browser and Client to different ingresses for the cross-replica
case. The [deployed replica procedure](#deployed-replica-acceptance) covers routing,
owner process loss and recovery evidence.

Clone or update this repository to the exact candidate on each Windows target.
In the approved Windows session, run the fixture from the repository root in
Windows PowerShell. Repeat from each authorized desktop or signed-in RDP session.

```powershell
.\tools\testing\remote-support-input-fixture.ps1 -CaseId group-e-managed-desktop -EvidencePath .\group-e-input.jsonl
```

Use the local indicators and fixture counters as evidence for actual delivered
input. Record the viewer's decoded frame and the corresponding target counts
for a click, key down and key up. Preserve only metadata in the shared report.

| Target and action | Expected observation |
| --- | --- |
| Enrolled dedicated workstation | Designate and enroll the dedicated account, then open Managed desktop from Fleet with a recent MFA login. Verify the persistent sharing indicator, decoded fixture, authorized click and key, and no per-session local approval. Repeat with a view-only role and with primary-only and all-display approvals. Verify Local Stop during held input and explicit End. |
| Dedicated workstation after reboot | Check that managed desktop is unavailable at the sign-in screen, and that the old viewer cannot attach. Sign in normally as the approved account and request a new grant under the original enrollment. Verify a fresh viewer and real input. Repeat with a different account and verify denial. |
| Enrollment and operator loss | Renew the enrollment while an old view is active. Verify the prior view closes and its attachment fails. Repeat with expiry, revocation, a removed scoped role and stale MFA. Keep an authorized test device in a second tenant as an isolation control. |
| Ordinary attended workstation | Verify managed modes are hidden for the ordinary operator. Deny the first attended request locally. Approve viewing on a fresh request and verify that input needs separate local approval. |
| Cross-replica managed desktop | Enter through one replica while another owns the Client. Open the enrolled desktop, verify fixture input, and abruptly stop the owning lab API process. Verify closure and held-input release. Restore the replica, open a fresh grant and exercise a job, terminal, file listing and presence. |
| Session administration | As an authorized tenant administrator, list active sessions over Fleet HTTPS with `GET /api/v2/tenants/{tenantId}/remote-support/v3/sessions`. Terminate an approved fixture session with `POST /api/v2/tenants/{tenantId}/remote-support/v3/sessions/{sessionId}/terminate` and a fresh JSON `requestId` GUID. Cookie-authenticated mutations require `X-NetRatel-Account-Request: 1`. Check the target view closes, history includes that termination and an operator from the other tenant is denied. |
| Windows Server Desktop Experience with no signed-in user | With a provisioned managed sign-in provider, verify normal Windows authentication, decoded RDP desktop and actual fixture input. Exercise disconnect, End access and Windows Sign out independently. Verify the bound OS session and unrelated sessions after each operation. |
| Dedicated workstation with no signed-in user | With the same supported provider, verify sign-in after reboot and record what happens to the physical console. Exercise expiry and revocation with the browser and the Windows authentication client connected. |
| Provider fault and replay | On the provisioned sign-in path, retry a consumed grant, attempt the wrong account and device, interrupt the provider and kill the current API owner. Verify the real connection closes within its lease and the next request requires current authorization. |

Mark every row **PASS**, **FAIL**, **BLOCKED**, or **NOT RUN**. A Windows sign-in
row is **BLOCKED** while Fleet reports `managed_sign_in_provider_unavailable`.
Attach redacted timestamps, mode and termination outcomes to
[#913](https://github.com/BostonTechnologies/netratel/issues/913). The installed
Group D migration, mixed-display, WAN and soak procedures continue independently.

### Cluster visibility and inventory capacity

Run the migration job before starting updated replicas. Start with one API
and Web pair on a disposable database. Open **Settings → Cluster**, confirm
membership and API readiness separately and compare the PostgreSQL connection
count with a server observation. Add a second API using the normal private
cluster network. Inspect both replicas, then verify the surviving access path
after a graceful stop. A missing database sample can indicate restricted
statistics access. Do not grant superuser or Docker privileges for this view.

Set `ClusterOperations__ExpectedReplicas` on every API when the desired count
is known. Include rolling overlap in the PostgreSQL budget. The
[cluster guide](../operations/cluster.md#deployment-inputs) covers optional
identity, version and digest inputs. The [inventory guide](../client/software-inventory.md#capacity-and-recovery)
covers admission limits, headroom, retry behavior and a disposable load run.
Review queue age, connection pressure and gateway health before rolling out
additional clients. Keep an updated worker available until queued work drains
before reverting to older API binaries.

### Private relay across API replicas

The default topology admits Remote Support on a single API replica. Explicit
relay configuration lets operator and Client requests arrive at different
replicas. Use the same migrated PostgreSQL database, API login and Data
Protection configuration across eligible API processes. Keep each private
TLS listener outside public gateway and container port mappings.

Configure these settings per API replica under `RemoteSupport:ReplicaRelay`
or use the corresponding `RemoteSupport__ReplicaRelay__*` environment variables.

| Setting | Value |
| --- | --- |
| `Enabled` | `true` on each participating replica. The Compose source profile defaults to `false`. |
| `ReplicaId` | Stable, unique GUID for this private API address. |
| `Port` | Private listener port, distinct from the API and agent gateway ingress listener ports. |
| `CertificatePath` | Read-only path to a unique PKCS #12 certificate and private key usable for TLS server and client authentication. |
| `CertificatePassword` | Password from the deployment's API secret configuration. |
| `Peers:<replica ID>:Address` | Fixed private HTTPS origin for every replica, including this one. |
| `Peers:<replica ID>:CertificateSha256` | SHA-256 fingerprint of the corresponding certificate. Configure the same map on each replica. |

The Client lifecycle connection assigns a short PostgreSQL lease to the
replica that serves its Windows inventory. That same replica owns support
sessions and their independently fenced media epochs. Other replicas relay
Remote Support traffic to the current owner over mutual TLS. The owner
validates the original login or enrolled Client, the exact session and the
one-use attachment grant. Controller input uses a separate connection pool
and admission budget from images.

If forwarding fails, check private addresses and certificate expiry, the
Client control registration, PostgreSQL connectivity and the route epoch.
Drain a replica by removing its public ingress and stopping it gracefully.
Existing views close and the Client registers on a reachable replica. After
a crash or lease expiry, retry from Fleet once inventory returns. Open a fresh
view if the old owner lost its Windows helper. The replacement requires a
fresh render and the applicable control authorization.

Before changing the deployment topology, select the candidate branch or tag
in **Actions → Optional integration validation** and run `remote-support-ha`.
The suite uses the selected workflow ref. Test the deployed HTTPS ingress and
native Windows lifecycle in a disposable environment. Record
route failures, render credit, active sessions and resource trends across a
sustained run. To roll back, end views, disable the relay on all replicas and
return Remote Support to a single API replica. Leave the additive lease table
in PostgreSQL. [Web gateway requirements](web-gateway.md#remote-support-replica-relay)

#### Deployed replica acceptance

Use three disposable API hosts A, B and C with separate ingresses. Place the
browser on ingress A, the Client lifecycle connection on B, and the Client
media ingress on C. Record the separate Web, PostgreSQL and Windows placements
before testing host loss. If any of these services share the failed host, record
their loss and recovery as separate observations.

From the operator device, use `curl` with HTTP/2 support to check every lab TLS
ingress using its own trusted hostname. Open a real viewer on the same deployment
and use browser developer tools to verify the viewer and independent control
connections upgrade to WSS. Confirm the Client's authenticated gateway uses
HTTP/2 and check the API owner in protected diagnostics.

```sh
curl --http2 --silent --show-error --output /dev/null \
  --write-out '%{http_version} %{http_code}\n' https://replica-a.lab.example/
```

On each API host, run the sampler from the matching source tree using
Python 3 and the host PID of that deployment's API process. For a Compose
deployment, obtain the PID from the exact API container.

```sh
api_container=$(docker compose ps -q api)
api_pid=$(docker inspect --format '{{.State.Pid}}' "$api_container")
python3 tools/testing/remote-support-ha-lab.py sample --pid "$api_pid" \
  --replica A --case owner-process-loss --phase active --seconds 300 \
  --interval 5 --output ./a-active.jsonl
```

Repeat at baseline, fault and recovery with unique output paths. Sample the
new PID after replacement and preserve the original process-exit record.
Pass `--interface` for the isolated lab interface to collect receive and
transmit byte counters. Keep host-interface traffic separate from per-viewer
throughput. Collect the available OpenTelemetry credit, input and replica
figures alongside the sampler output.

| Disposable lab case | Action and required evidence |
| --- | --- |
| Abrupt owner loss | Begin real view and control. On B, run `docker compose kill -s SIGKILL api` from its lab Compose directory. Verify the held input releases, the old route and controller fail closed, and the same installed Client registers through A or C. Require fresh consent and render acknowledgement before actual fixture input. Restart B with `docker compose up -d api` and verify the replacement stays usable. |
| Physical host loss | Power off only the disposable owner hypervisor using the lab controller. Record which ingresses and dependencies disappear. Verify fencing, registration and fresh consent on a surviving path. Restore the host and record stale-owner rejection. |
| Directed link partitions | On the disposable lab firewall, deny B→A and A→B private peer traffic in separate cases. In separate cases deny B→PostgreSQL and the return path. Preserve the browser and Client ingress under test. Observe renewal, expiry, owner replacement and denial of stale input. Restore each rule before the next case. |
| Graceful drain | Stop assigning new ingress traffic to B, then use `docker compose stop api`. Observe lease release, helper cleanup and replacement registration. Re-add B and check the replacement remains fenced. |
| Sibling traffic and slow viewers | Withhold one browser's render acknowledgement in the opt-in fixture and throttle a deployed viewer separately. Verify an admitted sibling view and the independent priority path retain their budgets. While Remote Support is interrupted, exercise a job, terminal, file listing and presence on the same enrolled Client. |

Run distinct LAN, 50 ms RTT / 5 Mbit/s and 150 ms RTT / 2 Mbit/s / 1%
loss profiles on the disposable lab WAN segment. Apply shaping at the lab
network boundary and measure achieved RTT, loss and throughput before recording
product observations. Keep the 50 ms profile for the epic's p95
input-to-render target of 350 ms. Start first-frame timing at consent with
the helper ready. Use a benign fixture click that changes the display and
measure until that change appears in the operator browser. Record p50/p95
from repeated actions, including the sample count. Activation, heartbeat and
transport acknowledgements are separate measurements.

The opt-in workflow drives 1, 10 and 25 concurrent synthetic reservation
attempts and verifies reclamation. The current shared limit is eight
active views, with two per tenant. On the deployed lab, run the same
offered loads against enrolled disposable targets spread across tenants.
Hold admitted views open while attempting the rest. Record actual peak
concurrency, capacity refusals and any other failure. For each scenario, use
one JSONL row per viewer attempt with `result` set to `admitted`,
`at_capacity`, `failed` or `not_run`. For admitted views, use arrays of
actual observations for `first_frame_ms`, `input_to_render_ms`, `fps`,
`mbps`, `credits_in_flight` and `input_queue_depth`. Omit a field when the
instrument is unavailable.

```sh
python3 tools/testing/remote-support-ha-lab.py summarize --viewers ./viewer-attempts.jsonl \
  --attempts 10 --profile 50ms-5mbit --output ./viewer-summary.json
```

For the eight-hour soak, use `--seconds 28800 --interval 15` on the host
samplers. Keep the intended concurrency with fresh consent whenever a view
expires. Record resource trends and reclamation after each fault and after
the last session. Retain actual measured rows alongside PASS, FAIL or NOT RUN
for each case and publish sanitized summaries in the acceptance tracker.
[Remote Support acceptance tracker](https://github.com/BostonTechnologies/netratel/issues/913)

## RatelDesk connections

Use [RatelDesk pairing](../integrations/rateldesk-pairing.md) to generate a code,
pair the systems, and save the tenant mapping and selected capabilities.
Pairing credentials stay protected on the server and are separate from
personal API/MCP credentials and native-agent keys. Upgrade both products
and pair afresh; the previous NetRatel ↔ RatelDesk setup is retired.

## Public client install links

The effective administrator `Site URL` under `/admin/branding` supplies the
public HTTPS origin for install-link URLs and, by default, the Client API
endpoint. Set it to the canonical public origin with no path, credentials,
query, or fragment; the application routes install links and API calls from
their known paths. The API rejects a missing, HTTP, localhost, private DNS
suffix, credential-bearing, path-bearing, query-bearing, or fragment-bearing
Site URL before it creates an install grant.

Set **Site URL** and **Gateway URL** on `/admin/branding`, or supply deployment
options on the **API backend**:

| Environment variable | Purpose |
| --- | --- |
| `Branding__SiteUrl` | Public Web/install-link origin; default REST, enrollment and artifact origin |
| `Branding__GatewayUrl` | Public HTTPS native HTTP/2 gateway origin |
| `ClientArtifacts__PublicBaseUrl` | Optional separate public REST origin; a single `/api` suffix is normalized away |
| `ClientArtifacts__PublicGatewayBaseUrl` | Compatibility alias for the deployment-owned gateway |

Deployment values take precedence and lock the corresponding Branding field.
The compatibility gateway alias also locks Gateway URL; conflicting nonblank
canonical and compatibility values fail API startup. Blank address variables
are treated as unset, so administrators can configure them in Branding.
Addresses must be public HTTPS origins on port 443, without credentials,
paths, queries or fragments. They are independent of the internal Web-to-API
address and the OIDC issuer URL.

Source and image Compose deployments map `NETRATEL_PUBLIC_ORIGIN` and
`NETRATEL_PUBLIC_GATEWAY_ORIGIN` to these API options. For a shared public
REST/gRPC hostname, explicitly set both:

```dotenv
NETRATEL_PUBLIC_ORIGIN=https://netratel.example.com
NETRATEL_PUBLIC_GATEWAY_ORIGIN=https://netratel.example.com
```

For split hosts, set the gateway variable to `https://grpc.example.com`.
Neither a new script nor a new link is generated until the effective web and
gateway addresses are configured. Existing links remain immutable; generate a
fresh link after setting Gateway URL.

Native Client Docker deployments bind typed startup options through:

```text
NetRatelCLIENT__Client__ApiBaseUrl=https://netratel.example.com
NetRatelCLIENT__Gateway__Endpoint=https://grpc.example.com
```

The client preserves packaged defaults < installed settings < deployment
variables < supported command-line overrides. REST-only enrollment and
`--auth-check` resolve the API options without requiring gateway initialization.

The generation dialog previews the public Web/install-link, REST/enrollment/
artifact, and effective gRPC origins with their sources. Preview requires the
same operator permission as creation, verifies the selected tenant, and
does not issue an enrollment code, create a grant, or contact these origins.
Creation resolves the current settings again and displays the values stored
with the newly generated link. Retrying the same request returns its original
script and endpoint snapshot, even after settings change. Older links retain
their recorded Web/API values; an unrecorded gateway or source is shown as
unknown rather than inferred from today's settings. Generate a fresh link
to pick up changed settings or installer templates.

These values describe the backend's installer selection for a new client.
Repair/update preserves a trusted existing explicit split gateway when the
link supplies no separate override, and deployment/command-line settings
retain their supported precedence. Check the installer's resolved-gateway
diagnostic and the client's effective configuration after restart; preview
does not inspect or change the target machine's existing settings.

Keep the public install URL on the branding Web origin (for example,
`https://web.example.invalid`). Route REST `/api/*` to the private REST listener
and gRPC `/netratel.gateway.v1.*` to the private **h2c** gateway listener,
preserving the dotted prefix and the entire request path. REST and gRPC may
share a public hostname but remain distinct backend listeners. Do not use
the internal Web-to-API URL or OIDC issuer as the public client endpoint.

The API stores each generated script and capability token with ASP.NET Data
Protection in PostgreSQL; the corresponding key ring in
`DataProtection__KeysDirectory` must be persistent and shared by all API
replicas. Keep the key ring and database in the same backup and restore set.
If a key is lost, public fetch fails closed and an operator must revoke the
affected grants and issue new links. Never put the key ring in a public webroot.

### API key-ring protection

Configure the API with a persistent `DataProtection__KeysDirectory` and retain the same `DataProtection__ApplicationName` on every replica. For provider authentication outside Development, enroll an RSA wrapping certificate with `DataProtection__WrappingCertificatePath`. Use an absolute path to a PKCS#12 file containing the private key. For a password-protected file, set `DataProtection__WrappingCertificatePasswordFile` to the absolute path of the password file. Mount the certificate and password separately from PostgreSQL and restrict them to the operator and API service account.

To enroll an existing ring, stop all API replicas sharing it and take an access-controlled backup of the database and key directory. From the API installation directory, with the API's key-directory and certificate environment variables loaded, run this one-shot command under the API service account.

```sh
dotnet NetRatel.API.dll --wrap-data-protection-keys
```

For a container deployment, run the same command inside a one-shot API container with the stopped replicas' key volume, wrapping credentials and settings mounted. The command wraps the existing key descriptors in place and preserves their IDs. Run it again if interrupted. On restart, the API checks for wrapped keys and attempts to open them before it serves requests. Test a previously saved Local secret and a protected historical job run after enrollment. Secure the pre-enrollment backup as plaintext key material under the deployment's retention policy.

For wrapping certificate rotation, configure the old certificate under `DataProtection__PreviousWrappingCertificates__0__Path` and, if needed, `DataProtection__PreviousWrappingCertificates__0__PasswordFile`. Set the new certificate as active on each replica. New keys use the active certificate. Retain every private wrapping certificate required by the oldest database and key-ring backup that can be restored. Back up the database, original key-ring files, wrapping certificates and separate passwords together as one recoverable set. If key validation fails, restore the matching files and certificates before restarting.

The Web application proxies `/clients/install/*` to the API so the displayed
URL returns a raw `.sh` or `.ps1` file without a browser session. Configure
your external proxy to forward that path to Web or API, avoid logging the
capability path or query string, and disable intermediary caching. The
application sends `Cache-Control: no-store`, `nosniff`, no-referrer, and
no-index headers. Externally managed proxy logs are outside application
logging control and require their own redaction rule. The supplied public
HTTPS Compose ingress suppresses access and error logs for this path; the
API also redacts its own request log and omits these URL-bearing HTTP spans.

Generated links contain immutable protected script snapshots. Updating the
installer template or publishing a replacement package does not rewrite an
issued script or archive. Revoke a link from the Clients management page (or
`POST /api/v1/client-install-links/{id}/revoke`) and generate a new link after
confirming the artifact, tenant, public origin, expiry, and service options.
Older links remain supported until they expire, are revoked, or exhaust their
enrollment allowance; an old package can still be recovered by starting a new
link generation rather than editing the protected URL or manually replacing
the downloaded script.

An operator can generate a link from **Clients → Artifacts → Generate script**,
inspect and copy its script and command, explicitly download the same script,
or revoke it. Management endpoints are under `/api/v1/client-install-links`;
the previous script file-response API remains available to existing callers.
Each link binds one tenant, runtime, verified local artifact version and SHA256,
install options, absolute expiry, and enrollment-use limit. Anyone holding an
active URL can spend its remaining authorized enrollment allowance. A script
fetch, HEAD request, preview, copy, or download does not spend a use; a
successful device enrollment does. Expiry, revocation, tenant deletion, and
exhaustion are checked on every public request. Revocation also disables the
underlying enrollment code, including copies of the script downloaded earlier.

Inspect the script before executing. Example commands use a placeholder
origin; copy the actual command from the generated result:

```bash
bash -o pipefail -c "curl -fsSL 'https://netratel.example/clients/install/<token>.sh' | bash"
```

```powershell
Invoke-WebRequest -UseBasicParsing -ErrorAction Stop 'https://netratel.example/clients/install/<token>.ps1' | Invoke-Expression
```

The shell command propagates a failed HTTP fetch. Installing a Linux systemd
service or macOS launch daemon requires root; installing a Windows service
requires an elevated PowerShell session. The macOS installer uses `launchd`
and `shasum`, while the Linux installer uses `systemd` and `sha256sum`.

## Bootstrap lifecycle

Before an instance is ready, the API keeps its lifecycle descriptor, journal,
key-material proof, and bootstrap proof under `Bootstrap:StateDirectory`
(default `/var/netratel/bootstrap`). Mount that directory on persistent
API-owned storage with owner-only permissions; it is part of the instance
backup and recovery set, not browser or Web storage.

On a fresh instance the API writes a high-entropy one-time proof to the private
`setup-proof` file in that directory. Read it only through an operator's local
or deployment-console access and submit it in the setup request body; never
put it in a URL, tracked configuration, screenshot, or browser storage. It
expires after `Bootstrap:SetupProofLifetime` (one hour by default) and a later
API restart creates a replacement. A deployment may instead mount an explicit
`Bootstrap:SetupProofPath`; replacing that secret with a different value and
restarting the API renews it. The API does not generate a replacement into a
deployment-managed secret mount.

`Bootstrap:AllowedOrigins` is an allow-list for browser-originating setup
requests. Leave it explicit for every public browser origin. Direct operator
and CLI-style requests have no `Origin` header; forwarded headers are not
trusted unless the host has configured ASP.NET Core trusted proxies.

Before ready, the API exposes only deliberate bootstrap status and setup
operations; it cannot expose business APIs or let the browser alter
deployment-owned provider configuration. The guided setup transaction creates
the initial local administrator and tenant only after a claimed proof and
selected-store validation. See [first-run setup](FIRST_RUN_SETUP.md). An
existing PostgreSQL/OIDC deployment is adopted only from durable NetRatel
continuity evidence; an unavailable configured store or missing bootstrap key
material intentionally enters recovery rather than fresh setup.

## Interactive browser authentication

`Authentication:Mode` may be `Local`, `Oidc`, `Hybrid`, or `Auto`. The source
and image Compose recipes expose it as `NETRATEL_AUTHENTICATION_MODE`. In `Auto`
(the default when unset), a deployment with a configured OIDC authority remains
OIDC-only, while an installation without OIDC selects local accounts. Set
`Hybrid` explicitly to offer both mechanisms. `Authentication:Local` controls
only the local browser-cookie name and the explicit
`AllowInsecureLocalhost` loopback-only source-evaluation switch. It is not a
general HTTP production mode: public local cookies remain secure, HTTP-only,
and same-site lax. Native local sign-in presents password first and MFA only
for an enrolled account; it never enables self-registration or a default
administrator.

Configure `Authentication:Oidc` with your OIDC authority, client identifier,
API scope, and callback paths. The user-facing application requires an
operator identity; it does not ship a default administrator, password, or
anonymous production mode.

The API independently validates browser access tokens from
`Authentication:Oidc`. Set its HTTPS `Authority`, API `Audience`, optional
`Audiences`/`ValidIssuers`, and the dedicated browser administrator group under
`Authorization:Oidc:AdminGroupId`. `NameClaimType` and `RoleClaimType` default
to `preferred_username` and `roles`. Provide `OIDC_CLIENT_SECRET` through your
secret mechanism; never place it in an appsettings file. `TokenEndpoint` is
required when your provider does not publish its refresh-token endpoint at the
usual Azure-compatible authority path. `Authority` and `TokenEndpoint` must use
HTTPS. Isolated disposable providers may use HTTP only in the Development
environment when `Authentication:Oidc:RequireHttpsMetadata=false`; the Web host
rejects that opt-out in every other environment.

An OIDC browser administrator with that exact `groups` claim uses their NetRatel application principal to open MCP Policies. The MCP consumer scope is separate from this browser authority. In **Admin → Access**, select an OIDC user by validated issuer and subject to manage their NetRatel assignments alongside local accounts. Tenant administrators can see OIDC principals already assigned to their tenant. The broader browser role-mapping cutover is tracked separately. [NetRatel #478](https://github.com/BostonTechnologies/netratel/issues/478)

An interactive circuit renews its OIDC session through a same-origin
`POST /auth/session/renew` before sending an API operation when its access token
needs renewal. The fresh HTTP response persists the protected cookie and any
rotated refresh token. The browser receives only an opaque correlation and
success status; tokens stay on the server or in the HTTP-only protected cookie.
The existing circuit and draft remain open. Rejected renewal requires normal
reauthentication and does not replay an API operation. With multiple Web
replicas, retain Blazor's connection affinity for both the circuit and this
same-origin request.

`Authentication:Azure`, `AzureAd`, `Authorization:Azure:AdminGroupId`, and
`AZURE_CLIENT_SECRET` remain temporary compatibility aliases for existing
deployments. New deployments must use the `Oidc` settings above.

For investigation execution, the API records bounded role/group facts only from
its validated OIDC identity, keyed by verified issuer and subject. This path
requires the provider access token to include `iat` and `exp`. Saved authority
expires with the access token and is checked against current operator-group
configuration on every worker admission. A newer token without the group/role
withdraws the saved authority; older tokens cannot restore it. Existing scoped
NetRatel role assignments remain the durable alternative for work beyond token
expiry. An expired proof pauses/denies execution until fresh sign-in or a current
role assignment. Integration credentials remain restricted to their current
tenant grants and expiry/revocation state. IdP revocation follows the provider's
access-token lifetime; no provider administration API is consulted.

OIDC discovery, issuer, audience, signing key, and lifetime validation remain
enabled. Identity-provider-specific administration APIs are not required for
ordinary browser sign-in.

## Machine-token bridge

`Authentication:MachineToken` is optional and disabled by default. When
enabled it validates an external OIDC token before creating its narrowly
scoped Web session. Configure HTTPS authority, audience, expected groups,
session roles, and permitted signing algorithms. This is distinct from API M2M
credentials and native-agent enrollment; do not reuse credentials between
those trust paths.

The API applies the same enabled/disabled contract. It only selects the
machine-token scheme when both configured issuer and audience match; human and
machine audiences can therefore share an issuer. When disabled, retained
machine settings do not authenticate a machine endpoint or add session roles.

Machine-token credentials require a dedicated audience distinct from the human
OIDC audience/client ID. The same issuer may serve both audiences; multi-audience
machine credentials are rejected to avoid ambiguous role augmentation. The
`Authentication:OidcAiAgent` section remains a compatibility alias only when
the canonical `Authentication:MachineToken` section is absent. A retained alias
cannot override a canonical disabled configuration.

## Reverse-proxy trust

The Web service ignores `X-Forwarded-For`, `X-Forwarded-Host`, and
`X-Forwarded-Proto` unless the direct peer is loopback or is explicitly listed
in `ForwardedHeaders:KnownProxies` or `ForwardedHeaders:KnownIPNetworks`.
Configure the public hostnames expected from that proxy in
`ForwardedHeaders:AllowedHosts`. For example, a deployment with an internal
proxy range can use:

```json
{
  "ForwardedHeaders": {
    "KnownProxies": ["203.0.113.10"],
    "KnownIPNetworks": ["2001:db8:1234::/48"],
    "AllowedHosts": ["netratel.example.com"]
  }
}
```

Do not add broad private-network ranges unless every sender in that range is a
trusted proxy. Direct local evaluation needs no configuration beyond the
loopback default.

### Agent authentication ingress

Web and API both limit agent enroll and token requests to 24 KiB and rate-limit
them by trusted source IP. If an Nginx ingress fronts Web, apply matching limits
before proxy buffering. Declare the limit zone in the Nginx `http` block and add
the scoped location to the existing NetRatel virtual host, retaining its proxy
headers and upstream.

```nginx
# In http
limit_req_zone $binary_remote_addr zone=agent_auth:10m rate=10r/s;

# In the existing server
location ~* ^/api/v1/agents/(enroll|token)/?$ {
    client_max_body_size 24k;
    limit_req zone=agent_auth burst=120 nodelay;
    limit_req_status 429;
    proxy_pass http://netratel_web;
}
```

## Integration credential expiry

The Integration editor treats the selected calendar date as a **UTC date**. A
credential selected for 29 February remains valid through
`2028-02-29T23:59:59.9999999Z`, regardless of the browser's locale or local
time zone. Select a later UTC date if the credential must survive into the next
day. The editor accepts dates from tomorrow through the next year and shows
the UTC interpretation before creation.

## Health endpoints

The API's `/health/live` and `/health/ready` routes and their
`/api/v2/mcp/operator/health/live` and `/api/v2/mcp/operator/health/ready`
aliases are protected by the same `HealthRead` policy. Updated MCP hosts use
the aliases through the existing operator-prefix gateway route; deploy the
alias-capable API before or with MCP. Existing monitoring clients may retain the
root routes. Use a deployment identity authorized by `HealthRead` for authenticated
monitoring. API health, the private MCP listener's host health and delegated
business admission remain separate observations.

For an HTTP reverse proxy that cannot authenticate health checks, operators can enable a separate private readiness listener. Set `IngressReadiness:Port` to an unused TCP port and `IngressReadiness:ProxyAddresses` to the proxy's transport IP addresses. With environment configuration, use `IngressReadiness__Port` and indexed keys such as `IngressReadiness__ProxyAddresses__0`. Permit only those proxies to reach the port on the deployment network. Keep it off public ingress and separate from the API, gRPC and replica relay ports.

Configure the proxy to use `GET /internal/ingress/ready` on the private probe port while forwarding application requests to the normal API port. The probe returns an empty `200` for a fresh local observation with ready dependencies and a successful replica pulse write and read. It returns an empty `503` during startup, dependency failure, stale observation or shutdown. Polling uses the API's existing local observation without issuing another database query. The setup-status route still describes installation state, and both operational `HealthRead` routes retain their authentication.

## Web gateway and operator tooling

[Web/YARP routing](web-gateway.md) documents the selective API allowlist, generated private Compose destinations, explicit overrides and optional same-origin MCP. [Shared CLI/stdio configuration](../integrations/configuration.md) covers isolated profiles, deterministic precedence and secret references. The [HTTP MCP reference](../mcp-http/configuration.md) contains the complete ingress/outbound/delegation Docker mapping; its [setup guide](../mcp-http/setup.md) distinguishes browser client approval from administrator deployment setup.

## Diagnostic logging and Docker retention

Application diagnostics default to **Warning** (Warning, Error and
Critical/Fatal). API, including its restricted bootstrap host, Web and HTTP MCP
use `NetRatelLoggingOptions` from `NetRatel:Logging` for the actual Serilog
logger and its console, OTEL and application-consumer forwarding. Stdio MCP
uses the same options with its console provider exclusively on **stderr**;
stdout remains the MCP protocol. The native Client loads the same options
before its startup diagnostics, using its packaged/installed configuration and
environment/command-line precedence. Its file, console and runtime diagnostic
stream share that threshold. Existing untyped Client calls retain the runtime
buffer's established fatal/error/failed/warn/debug classification; explicit
level calls carry that level through to the buffer. Category names are
`NetRatel.Client.<bracketed prefix>` (for example `NetRatel.Client.Gateway`),
with `Other` for unprefixed diagnostics. Shared legacy configuration diagnostics
use `NetRatel.Shared`.

| Process environment key | Default | Meaning |
| --- | --- | --- |
| `NetRatel__Logging__MinimumLevel` | `Warning` | Global diagnostic threshold |
| `NetRatel__Logging__Overrides__<category>` | No overrides | Longest matching, case-sensitive category prefix wins |

Accepted levels are `Trace`, `Debug`, `Information`, `Warning`, `Error`,
`Critical` and `None`. Invalid levels, more than 64 overrides, or empty/control
character/over-128-character categories fail startup clearly. Environment keys
use .NET's `__` hierarchy syntax. Standard host configuration precedence
applies: packaged appsettings, environment-specific appsettings, environment,
then command line. The native Client also loads installed `clientsettings.json`
before environment and command line. Restart the process after edits. The
canonical `NetRatel:Logging` section controls diagnostic emission;
`Logging:LogLevel` and `Serilog:MinimumLevel` do not override it. For example,
run a native Client or stdio MCP with `NetRatel__Logging__MinimumLevel=Information`,
or add `NetRatel__Logging__Overrides__NetRatel.Client.Gateway=Debug` to its
service environment for narrower diagnostics. Do not put dotted variable names
in a shell assignment; use the service manager, an env file, or `env 'key=value' command`.

The request-path categories `Microsoft.AspNetCore.Hosting.Diagnostics` and
`Yarp.ReverseProxy` remain at least Warning even during a diagnostic opt-in:
public installation paths are bearer capabilities. Existing HTTP trace
exclusions and command-line/token redaction remain in force. One compact JSON
console record is emitted for each admitted hosted event. The default .NET
console provider is removed to avoid its duplicate forwarded record; OTEL and
application log consumers remain connected. Traces and metrics retain their
existing independent configuration. CLI command results, requested task and
terminal output, setup prompts and migration progress are product output and
retain their existing behavior; they are not diagnostic records.

Compose exposes `NETRATEL_LOG_MINIMUM_LEVEL` (default `Warning`) and maps it to
`NetRatel__Logging__MinimumLevel` in API/Web/HTTP MCP. For a category override,
add the actual key under the selected service's `environment` in your local
Compose override; putting an arbitrary key in Compose's interpolation `.env`
does not by itself pass that key into a container. For example:

```yaml
services:
  api:
    environment:
      NetRatel__Logging__Overrides__Microsoft.EntityFrameworkCore.Database.Command: Information
```

Docker retention is a separate **HostConfig** setting, not a .NET option.
Supported source/release Compose recipes use `json-file` with quoted string
options and these interpolation inputs:

| Compose `.env` input | Default | Unit |
| --- | --- | --- |
| `NETRATEL_DOCKER_LOG_MAX_SIZE` | `200m` | Maximum file size; Docker `k`, `m`, `g` suffixes |
| `NETRATEL_DOCKER_LOG_MAX_FILE` | `5` | Positive number of retained files |

The approximate 1 GB budget is **per container**, including infrastructure and
one-shot containers, not a global host cap. Allow space for all containers,
volumes, databases, images and file-system overhead. HTTP host setup preserves
an explicit operator `logging` section (driver and options); it adds these
defaults only when the section is absent. Operators using another driver own
its corresponding options.

From the deployment host terminal with Docker Engine and the Compose plugin
installed, inspect rendered settings, then recreate affected containers after
changing either driver or retention options (`restart` alone does not apply
HostConfig changes):

```sh
docker compose --env-file .env -f compose.images.yaml config
docker compose --env-file .env -f compose.images.yaml up -d --force-recreate
container_id="$(docker compose --env-file .env -f compose.images.yaml ps -q api)"
docker inspect --format '{{json .HostConfig.LogConfig}}' "$container_id"
```

Use `compose.yaml` instead of `compose.images.yaml` for a source deployment;
include the same selected overlays on every command. Obtain Docker/Compose
through the [installation prerequisites](../../release/INSTALL.md).

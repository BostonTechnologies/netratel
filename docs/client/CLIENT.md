# Native Client

For enrolled-client backend outage recovery, native refresh-rotation
compatibility and backend-first canary rollout, see
[Native client outage recovery](CLIENT_OUTAGE_RESILIENCE.md).

Install the Native Client only from an owner-approved release artifact and its
matching `netratel-client-manifest.json`. The release rehearsal verifies the
manifest, required sidecars, and archive integrity; Linux packages additionally
exercise the native PTY helper.

For a first enrollment, obtain a short-lived enrollment code from an authorized
operator and run the packaged executable with the deployment API URL:

```sh
NetRatel.Client --enroll replace-with-short-lived-code --api https://netratel.example.invalid
```

Treat enrollment codes and persisted agent credentials as secrets. Do not copy
them between machines or use an operator OIDC credential in their place. A
Client that has not enrolled exits rather than starting an unauthenticated
service.

## Fleet installation on Alpine x86-64

For Alpine x86_64, choose `linux-musl-x64` in Fleet, pass `--runtime linux-musl-x64`
to `netratel onboarding-v2` commands that accept a runtime, or set `runtime` to
`linux-musl-x64` in the `netratel_onboarding` request. Use the same runtime for
the installer download and enrollment. Reconnect MCP clients after an upgrade
to refresh the advertised runtime list.

Use `linux-musl-x64` on Alpine x86_64 with musl and a running OpenRC
installation. Use `linux-x64` on glibc x86_64 with systemd. The release
archive checks run on Alpine 3.24. The OpenRC integration fixture uses
Alpine 3.22. Verify the runlevel, outbound HTTPS, DNS, clock, trusted CA
certificates and access to signed Alpine package repositories before starting.

1. In **Fleet → Installation → GitHub releases**, import and approve the
   required release. Select its `linux-musl-x64` package.
2. Choose **Generate deployment script**, select the tenant and verify
   the API and gateway shown in the preview. Choose a short validity period
   and the required enrollment count. Leave **Install as Service** and
   **Silent install** enabled for unattended setup.
3. Select **Generate link** and run the entire command as root on that
   machine. Keep the URL, command and downloaded script private. The command
   uses BusyBox `sh`, `mktemp` and TLS-capable `wget` to fetch the complete
   script into a temporary file. A private CA must be trusted before the
   first download.
4. Verify the service and default runlevel below, then check **Online**,
   version and agent identity in Fleet. A running supervisor alone cannot
   confirm successful enrollment.

The service installer checks architecture, libc and OpenRC before adding
missing dependencies with `apk`. The `openrc` package must already provide
`openrc-run`, `rc-status`, `rc-service`, `rc-update`, `supervise-daemon` and
`start-stop-daemon`. To provision dependencies ahead of time or run a
console installation, an administrator can install the same package set.

```sh
apk add --no-cache bash python3 curl coreutils ca-certificates \
  icu-data-full icu-libs krb5 libgcc libssl3 libstdc++ tzdata
```

Console installation leaves system packages and services unchanged and
requires external supervision and updates. In service mode OpenRC starts
`netratel-client` at the default runlevel and supervises it with bounded
restarts. Use these commands as root as needed.

```sh
rc-update show default | grep netratel-client
rc-service netratel-client status
rc-service netratel-client stop
rc-service netratel-client start
rc-service netratel-client restart
tail -n 60 /var/lib/netratel/logs/service.log
tail -n 60 /var/lib/netratel/logs/updater.log
```

### Alpine upgrades and recovery

Keep `/var/lib/netratel/agent.dat`, its protection material, and the
`/var/lib/netratel/update` state on the same host. The generated launcher
uses `/opt/netratel/client/current` and the installed API and gateway
settings. The managed updater validates the candidate, carries forward
`clientsettings.json`, and keeps the previous version for rollback.
Choose the same runtime in Fleet and approve the update under the usual
client policy. The `netratel-update` helper runs only for an update request.
Its log appears after the first attempt. Keep logs and state files private.

* **Accepted** requires a matching readiness receipt from the gateway.
  Verify authenticated presence under the original tenant and agent.
* **RolledBack** means the previous version reported back. Check the failure
  reason and correct the candidate or connectivity before resuming updates.
* For **RollbackUnverified**, check the current symlink, service status,
  client logs, gateway reachability and update result before intervening.
  Avoid deleting state or forcing the updater past its exclusive lock.

Clients packaged before OpenRC update support require a one-time service
installation of an OpenRC-capable release. For repair, generate a fresh
service command for the same tenant and endpoints. Reconcile a custom init
script or `/etc/conf.d` override first. The installer refuses to replace
unrecognized services. Keep the original identity and verify it after a
restart. Docker image deployments continue to use their image lifecycle.

### Optional OpenRC enrollment check

Run this check on a disposable Linux x86_64 Docker host with a local
default bridge, an available HTTPS port 443 on its gateway, access to
Alpine package repositories and a host CA bundle at
`/etc/ssl/certs/ca-certificates.crt`. The test starts a temporary PostgreSQL
database and API, issues a private test certificate, and installs the
approved Client in a fresh Alpine container. Use Docker Engine 28 or newer
with isolated internal bridge support, a private IPv4 interface for the Server
fixture and the SDK selected by `global.json`. From a shell at the repository
root, use the version, source commit and archive digest from the same verified
publication record.

```sh
export NETRATEL_ALPINE_ARCHIVE='/absolute/path/to/verified-client.tar.gz'
export NETRATEL_ALPINE_VERSION='<version>'
export NETRATEL_ALPINE_SOURCE='<40-character source commit>'
export NETRATEL_ALPINE_SHA256='<lowercase archive SHA-256>'
dotnet test --project src/NetRatel/NetRatel.API.IntegrationTests/NetRatel.API.IntegrationTests.csproj \
  --filter-method AlpineOpenRcAcceptanceTests.FreshAlpineServiceEnrollsOnceAndRejoinsAfterServiceAndContainerRestart \
  --minimum-expected-tests 1
```

The test verifies a single enrollment and fresh authenticated heartbeats
for the same agent after a service restart and after restarting the container
with a fresh `/run` and entering the default runlevel. A scheduled TCP probe
must reach a private listener from the Client before and after the service
restart. The test also checks that the Server cannot reach that listener, then
assigns the same sensor to a separately approved Server fixture.

For a compatibility run, repeat the four exports using the verified archive
and publication metadata of a Client predating the sensor protocol. Use
`--filter-method AlpineOpenRcAcceptanceTests.PreSensorClientKeepsPresenceWithoutAdvertisingProbes`
in the same command. The Client must reconnect and remain unavailable for
sensor work.

Verify actual guest boot and managed updates on a disposable native OpenRC
installation. Reboot
the guest, confirm the same Fleet identity, then exercise an approved upgrade
and a controlled candidate that fails readiness. Check the rollback result
and confirm the same agent reconnects on the prior version.

## Alpine x86-64 client archive

Download the release's `netratel-client-<version>-linux-musl-x64.tar.gz` and
matching `SHA256SUMS`. On Alpine 3.24 x86_64, install the system libraries and
bash with `apk` from an Alpine administrator terminal.

```sh
apk add --no-cache bash ca-certificates icu-data-full icu-libs krb5 libgcc libssl3 libstdc++ tzdata
```

In the Alpine terminal for the account that will run the client, start in the
downloads directory. Substitute the downloaded release version and use Alpine's
bundled `sha256sum` and `tar`.

```sh
version='<version>'
archive="netratel-client-$version-linux-musl-x64.tar.gz"
awk -v name="$archive" '$2 == name { print }' SHA256SUMS | sha256sum -c - &&
  tar -xzf "$archive" && cd netratel-client-linux-musl-x64
```

From the extracted directory, check the client and its native terminal helper.

```sh
export NetRatel_CLIENT_LOG_DIR="$PWD/logs"
./NetRatel.Client --version
./NetRatel.Client --terminal-pty-self-test-native
```

Enroll the client with the command above using `./NetRatel.Client`, then start it
in the foreground with `./NetRatel.Client`. The archive includes .NET and uses
Alpine's native musl loader. Bash is required for the forced-native PTY check.
For this manual archive installation, install and update the files manually.
For OpenRC supervision use [Fleet installation](#fleet-installation-on-alpine-x86-64).

## Installation identity

Each machine must enroll independently. Cloning an enrolled installation also
copies its device identity and protected credentials. Preserve the tenant/agent
binding, credential store and runtime state when updating or recovering an
existing installation. Use a fresh machine image for a separate test client.

On Windows, the credential and device-key store is
`%ProgramData%\NetRatel\agent.dat`; the pending native-refresh exchange is beside
it. A different executable directory, Windows account, log directory or
`Client:AutoUpdate:StateDirectory` does not create a second installation identity.
Updater, service and offboarding state also belong to that installed host.

Verify an installation using the running service's actual executable, its
`--version` output and `netratel-client-manifest.json`, together with the same
client's tenant/agent binding and authenticated gateway presence. Generate
installer scripts and import client packs through
[Agent Installers & Updates](#release-import-and-instance-automation).

## Client telemetry

On **Clients**, open a computer's telemetry dashboard. **Live** shows that computer's stream when you have `telemetry.read`. Open **History** to view retained CPU, memory, disk, per-interface network and watched-service metrics with `monitoring.read`. History works for an offline computer or one without a current snapshot when observations have been retained. The dialog keeps the selected computer and your History filters while you switch tabs.

For a comparison with **Monitoring → Metrics**, use the same custom dates, displayed time zone and resources. Compare the server's Received/Sent byte totals and coverage for the selected adapter. Use **Refresh metrics** to reload a fixed range. Tenant collection and retention are edited separately under **Tenants → Edit Tenant → Metrics**. [Monitoring metrics and retest steps](../operations/MONITORING.md#retest-the-metrics-controls)

## Client labels and offboarding

On **Clients**, the compact **Edit client** action beside Services edits the
friendly name and comma-separated tags. For example, set `Dispatch Server`
with `Prod, Factory1`. The reported hostname remains read-only and appears
once; an empty friendly name, or one equal to the hostname, does not add a
second name. Tags can appear without a friendly name. Names are limited to
128 characters, with up to 20 tags of 48 characters each; surrounding spaces
and duplicate tags are normalized. These labels belong to the client record
and can be edited while it is offline. Editing and removal require client
management permission for that client's tenant.

Cards and the table display the client's reported network address, supporting
IPv4 or IPv6. This is the native client's selected local interface address,
so a NAT or reverse proxy address need not match it. An omitted address in a
later identity report preserves the last known value, including while the
client is offline; **Not reported** means no valid address has been recorded.
Search includes the friendly name, tags and reported address. Updating Web/API
can expose an address already reported by an existing client; it does not
require that client to support uninstall.

### Choose the removal action

Use **Remove client** to review the tenant, hostname, client ID and last-seen
time before removing a duplicate. A shared hostname does not establish which
enrolled identity is the obsolete record.

| Action | Effect on the computer | When the record disappears |
| --- | --- | --- |
| **Remove from platform** | Leaves installed software in place. Revokes the client's platform access. Available for offline records too. | After the removal is saved. |
| **Uninstall and remove** | An independent native helper stops and removes the managed service, installation files and installation credentials. Client logs are retained. | After the API accepts a successful helper receipt confirming both service and file removal. |

Platform removal retains an auditable tombstone, the operator and the supplied
reason. It revokes access and refresh credentials, invalidates connection
ownership and cancels pending connection admissions in the same database
transaction. The removed identity cannot reconnect or recover enrollment with
its existing device key. Repeating record removal is idempotent.

Uninstall requires an enabled, online client with a current control connection
advertising `uninstall-v1`. Deploying Web/API alone cannot add that capability
to older native binaries: install an approved native build that implements it.
The requested operation is saved before dispatch, and its helper can continue
independently of the service or browser. Going offline is not completion
evidence. A confirmed failure or missing confirmation retains the client record
and its operation status for investigation.

For a pending operation, **Retry request** reuses the same operation identity
while the client is eligible and its confirmation window remains open. The
initial removal must start within its short dispatch deadline; retry can renew
that deadline without replacing the operation. The helper persists its result
and retries delivery, including after a restart, for up to the operation's
24-hour confirmation window. Expiry does not delete the record or prove that
the local installation remains intact. Inspect the computer and the saved
failure reference before taking further action. **Remove record only…** is an
explicit fallback when confirmation remains pending or has expired; it revokes
platform access without waiting for a helper that may still be running.

### Linux credential protection

The Linux client protects its enrollment identity and refresh journal with a
private AES-GCM key stored separately from its agent state. A native system
installation uses `/etc/netratel/agent-protection/credential.key`. Persist
`/etc/netratel/agent-protection` on a separate volume when recreating a Linux
client container with persisted agent state. Alternatively, mount a private
32-byte key file outside the state directory and supply its absolute path as
`NetRatel_CREDENTIAL_PROTECTION_KEY_FILE`. The file must be readable by the
service account and inaccessible to group and other users.

On upgrade, the client rewrites a readable legacy record under the new key.
Keep the key with the installation during recovery. Revoke and reenroll any
client whose old identity may already have been exposed.

### Native uninstall eligibility and acceptance

The initial implementation verifies the installed manifest and an owned service
running with the following default layouts:

| Runtime | Service identity | Installation and state |
| --- | --- | --- |
| Windows x64 | `NetRatel.Client` running as LocalSystem | `%ProgramFiles%\NetRatel\Client\versions\<version>`; credentials and update state under `%ProgramData%\NetRatel` |
| Linux x64 | `netratel-client.service` running as root under systemd | `/opt/netratel/client/versions/<version>`; credentials and update state under `/var/lib/netratel`; generated units under `/etc/systemd/system` |

The gateway must use HTTPS. Custom installation roots or updater state
directories, a custom credential machine identity, interactive/user installs,
containers, macOS and other runtime IDs do not advertise this capability.
Unprotected paths, unexpected links, changed device identity or service files,
and unsupported service overrides can prevent preparation or removal. The
helper uses the existing installer/updater lock and verifies ownership before
deleting files; it does not provide a general-purpose remote uninstall command.

**Manual Windows and Linux acceptance is pending.** Before declaring this
capability ready for deployment, validate on disposable machines with the
supported native build:

1. Edit/clear labels, search tags and IPs, and remove an obsolete offline record
   without changing the other enrolled identity.
2. Uninstall an online service; verify the service, installation and credential
   files are gone, then confirm the record is removed only after the receipt.
3. Interrupt receipt delivery and restart the helper host; verify the durable
   operation remains visible and the same result is retried without repeating
   a completed removal.
4. Exercise a changed installation, pending/expired confirmation and explicit
   record-only fallback; verify failures preserve the record and audit trail.

Enhancement tracking: [client labels #190](https://github.com/BostonTechnologies/netratel/issues/190),
[client offboarding #191](https://github.com/BostonTechnologies/netratel/issues/191),
[reported addresses #192](https://github.com/BostonTechnologies/netratel/issues/192).

## Script interpreters

Commands and library scripts run in external processes under the Client's
executing account. PowerShell scripts require an installed interpreter:
`Pwsh` selects `pwsh`, and `WindowsPowerShell` selects Windows PowerShell on
Windows. An explicit selection fails if that interpreter is unavailable.
For a PowerShell script, `Auto` prefers `pwsh` and can fall back to Windows
PowerShell on Windows; Linux and macOS require `pwsh`. General shell commands
retain the platform's existing automatic shell selection.

The Client reports installed shell capabilities and uses the same executable
resolution for command and library-script execution. Service accounts can use
standard Windows interpreter locations even with a restricted `PATH`.
Script `#requires` directives remain enforced by the selected PowerShell
interpreter. The Client does not provision interpreters. A missing interpreter
fails that task while the Client continues accepting other work.

Installed settings may still contain `UseInProcPowerShell`; that retired key
is ignored. Legacy `RunPowerShell` and `ExecPs` dispatches use external
PowerShell while retaining their result array. Canonical command and library
tasks retain their exit-code/stdout/stderr result envelope.

## API and gateway endpoints

Set `Client:ApiBaseUrl` to the public HTTPS origin used for enrollment and HTTP
API calls. The Client uses that same URL for its gRPC gateway when
`Gateway:Endpoint` is absent or empty in an existing/manual configuration.
New public installers require explicit Site URL and Gateway URL values on
Branding, or the API deployment options `Branding__SiteUrl` and
`Branding__GatewayUrl`. Windows, Linux and macOS installers persist both
addresses, including an explicit same-host gateway. For native Client Docker
deployments, set `NetRatelCLIENT__Client__ApiBaseUrl` and
`NetRatelCLIENT__Gateway__Endpoint`. Gateway operations use the configured
endpoint. Attended Windows Remote Support V3 requires matching Client, API and
Web releases. Terminal support depends on the Client host's available shells
and PTY capabilities.

### Attended Windows support

Install or upgrade the Windows x64 Client using the authorized Fleet installer
or the supported Client update path. These paths verify the release archive
before installing it. The LocalSystem service checks the protected install
layout and compares its executable to the SHA-256 in the packaged manifest.
The same executable launches the support helper in the exact chosen Windows
logon after approval. The signed-in user grants consent and can end sharing locally.

The helper uses native Win32 controls and scales with the Windows DPI context.
Windows 10 version 1703 or later and equivalent Server builds use per-monitor
DPI awareness when available. Older eligible builds use system DPI awareness.
WinUI 3 would add a Windows App SDK dependency and raise the UI's OS floor.
The native dialogs use the existing self-contained Client and Windows system
controls. [Windows App SDK system requirements](https://learn.microsoft.com/windows/apps/windows-app-sdk/system-requirements)

| Windows x64 interactive desktop | Runtime eligibility | Phase C native acceptance |
| --- | --- | --- |
| Windows 11 | Microsoft-supported release and edition | NOT RUN |
| Windows 10 | Microsoft-supported LTSC or IoT LTSC editions listed for .NET 10 | NOT RUN |
| Windows Server 2025, 2022, 2019 or 2016 Desktop Experience | Microsoft-supported release and interactive desktop | NOT RUN |
| Windows Server 2012 R2 or 2012 with a graphical installation | Requires applicable Microsoft ESU coverage and .NET 10 support | NOT RUN |
| Windows Server Core and Windows Server 2008/R2 | Outside the V3 interactive desktop scope | NOT RUN |

Verify the specific edition, servicing channel and current support before testing. The Client's runtime eligibility and its graphical desktop acceptance
are independent. [.NET 10 supported operating systems](https://github.com/dotnet/core/blob/main/release-notes/10.0/supported-os.md)

Updated Windows Clients advertise optional text paste, attended voice and Windows recording redirection separately. The interactive helper owns CF_UNICODETEXT and attended WASAPI devices in the selected logon. A voice request releases remote control before showing a separate Accept / Decline prompt. Hanging up leaves screen sharing open. Stop sharing ends both. Device or logon loss requires a fresh call. The service reads the Windows recording redirection policy and never installs an audio driver or changes default devices. See the [operator controls and opt-in Windows lab](../operations/remote-support-input-and-voice.md).

The supported Client service advertises Remote Support automatically. Set the
tenant and device access in [NetRatel settings](../deployment/CONFIGURATION.md#attended-windows-remote-support).
To inspect startup and support logs, run the following in PowerShell on the Client.

```powershell
Get-ChildItem "$env:ProgramData\NetRatel\Client\logs\service" -Filter 'netratel-client-service-*.log' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1 |
    Select-String -Pattern 'Remote Support V3' | Select-Object -Last 10
```

Check the service startup `[Client] LogFile=` entry for the effective log path.
The service environment can override the default log directory.
The running service logs `Remote Support V3 readiness=ready` and
`Remote Support V3 control gateway admitted`. With an active console or RDP
logon, look for `Remote Support V3 inventory sent` with an `eligibleSessions`
count greater than zero. This count comes from the Windows sessions the
service can target, including an active RDP desktop reached through a gateway.
The Client ends the affected view when Windows switches to a protected desktop.
Have the Windows user resolve the prompt locally, return to their usual desktop,
and request a fresh view. For a logon change, select the current session and
request fresh approval. Capture the view end reason and any independent
control gateway retry or admission before restarting the service.
For repeated-session failures, use the support session reference from Web
history and the presence epoch from the Client log to correlate stop, control
disconnect, retry and inventory events.
The support dialog shows the current blocker. For an unsafe installation or
digest mismatch, repair using the official Windows installer or verified
recovery package. Use an enrolled HTTPS gateway and the
[attended support configuration](../deployment/CONFIGURATION.md#attended-windows-remote-support).

The consent prompt and sharing toolbar use native Win32 controls on Windows
desktop and Windows Server with Desktop Experience. The toolbar opens near the
top centre of the shared primary display without activating it. Drag its
caption to reposition it. Closing the toolbar or selecting **Stop sharing**
ends the session. An operator with permission can request keyboard and mouse control after the first live frame.
Windows asks separately for approval and shows **Stop control** while the
lease is active. Stopping control leaves the view open. See the
[attended control setup](../deployment/CONFIGURATION.md#attended-keyboard-and-mouse-control).

For interactive acceptance, open the support dialog from the card. Select the
intended unlocked logon, allow consent, verify the first frame and live changes,
and end sharing on the target desktop. Check that the browser clears the
display. Repeat with consent denied, another logon, and an operator outside the
approved tenant. Record results again after restarting the service, rebooting
Windows, and applying an authorized Client update. Run against the intended
WAN ingress separately from a local-network check.

Disable Remote Support in the tenant or device settings before rollback.

### Shared HTTPS gateway routing

For a shared public host, route the gateway's protobuf service namespace to the
API's private h2c gateway listener. The connection path is:

`Native Client -- HTTPS / HTTP/2 --> reverse proxy -- h2c --> API gateway listener`

Keep the existing Web and REST routers separate. This compact Traefik
file-provider fragment shows only the gateway router and service:

```yaml
http:
  routers:
    netratel-grpc:
      rule: "Host(`netratel.example.com`) && PathPrefix(`/netratel.gateway.v1.`)"
      entryPoints: [websecure]
      priority: 100
      service: netratel-grpc
      tls: {}
  services:
    netratel-grpc:
      loadBalancer:
        servers:
          - url: "h2c://api:9223"
```

The trailing dot in the gRPC `PathPrefix` keeps this router scoped to the
protobuf package. The proxy terminates public TLS and uses h2c only on its
private hop to the API listener. Do not add path rewriting. Set the entrypoint,
TLS certificate configuration, backend address, and router priority for your
deployment. Forwarding this package prefix does not bypass per-RPC
authentication or the API's authenticated-peer, tenant, current-session, and
protocol checks. If the gateway is instead on a dedicated public host, a
Host-only router can send that host to the same h2c listener; set
`Gateway:Endpoint` to its public HTTPS URL, for example
`https://grpc.example.com`.

### Sustained Traefik gateway streams

`Connect` keeps one authenticated HTTP/2 request body open while exchanging
heartbeats and acknowledgments. In Traefik v3.7.13,
`entryPoints.<name>.transport.respondingTimeouts.readTimeout` defaults to 60s
and bounds reading the **entire request body**. A heartbeat every 15 seconds
does not extend that absolute deadline. Admission and a successful short RPC
therefore do not establish that a gateway stream can remain connected.

For an unbounded gateway stream, use a dedicated gateway entrypoint with
`readTimeout: 0s`, as shown in
[`docs/deployment/traefik-gateway-static.yaml`](../deployment/traefik-gateway-static.yaml).
This changes only the conflicting body-read deadline. Merge that fragment into
the operator-owned **static** configuration and restart Traefik; retain the
deployment's other entrypoints, timeouts, trusted forwarded headers, TLS,
network boundaries and authentication controls. The fragment reserves port
8443 for the gateway. Bind and expose it according to the deployment's policy,
and set the native `Gateway:Endpoint`/installer Gateway URL to its actual public
HTTPS origin, for example `https://grpc.example.com:8443`.

An existing streaming entrypoint can retain its validated setting. For a
CLI-managed `websecure` entrypoint the equivalent setting is
`--entryPoints.websecure.transport.respondingTimeouts.readTimeout=0s`.
This is separate from investigating renewal `DataLoss`; neither the proxy change
nor healthy heartbeats establishes the cause of that status. Source
implementation does not alter the live proxy or remove the client
outage-recovery policy.

Attach the gateway router to that listener, keeping the exact namespace and
private h2c service mapping:

```yaml
http:
  routers:
    netratel-grpc:
      rule: "Host(`grpc.example.com`) && PathPrefix(`/netratel.gateway.v1.`)"
      entryPoints: [netratel-gateway]
      priority: 100
      service: netratel-grpc
      tls: {}
  services:
    netratel-grpc:
      loadBalancer:
        servers:
          - url: "h2c://api:9223"
```

A separate hostname on the same `websecure` listener does **not** isolate this
setting: an entrypoint timeout applies to every router on that listener,
including Web and REST. Dynamic router configuration and Docker labels cannot
override the static body-read timeout per gRPC route. A dedicated listener or
gateway-only proxy provides that isolation. Do not apply this reference fragment
as a replacement for the whole static configuration or relax all proxy timeouts.

Review `writeTimeout` independently: a finite value must accommodate the
intended response stream lifetime. `idleTimeout` describes idle keep-alive
connections; upstream `serversTransport.forwardingTimeouts`, HTTP/2 ping
settings and keep-alive GOAWAY policies concern other boundaries. Preserve
those settings unless evidence identifies a separate conflict. The gateway
still enforces agent authentication, tenant/agent/current-session identity,
frame sequence and heartbeat acknowledgment validation. Streaming-compatible
transport does not extend an expiring credential or bypass refresh/readmission.

The generic `tools/ci/tests/traefik-gateway-routing.sh` regression pins
**fixture** Traefik v3.7.13 and keeps the original exact gRPC route, dotted
namespace near-miss, REST fallback and TLS-to-h2c assertions. It sends framed
synthetic heartbeat requests with ACKs every 15s on one request per profile:
the default entrypoint ends near 60s, while changing only `readTimeout` to zero
and a direct h2c control remain open for 195s with no reconnect. The native
authenticated-handler probe is an additional hosted test using that same
fixture; synthetic responders alone do not establish product admission,
credential renewal or presence behavior.

For a supported deployment, record actual proxy/client/API versions and
digests, effective static and dynamic configuration, the intended session
lifetime, token expiry time, and sanitized ACK/session/disconnection evidence
across several former timeout windows. Record reset/GOAWAY direction only when
observed. The fixture version and its reproduction do not identify the
reported deployment's version or prove the cause of its disconnects. Keep
credentials, request/response bodies and capability install URLs out of logs.
See the version-specific
[entrypoint reference](https://github.com/traefik/traefik/blob/v3.7.13/docs/content/reference/install-configuration/entrypoints.md)
and
[upstream transport reference](https://github.com/traefik/traefik/blob/v3.7.13/docs/content/reference/routing-configuration/http/load-balancing/serverstransport.md)
before applying the profile to another version.

Generated install links are immutable snapshots. After deploying an updated
candidate, create a fresh link for validation; an existing link does not pick
up a newer installer script. Never reuse an exposed or consumed enrollment
grant.

The package includes runtime-specific update helpers and a manifest. Preserve
the existing installation identity and rollback material during an update; do
not bypass ordinary downgrade protection or point a Client at an unapproved
feed. Install a Client from the matching completed release after verifying its
checksum, manifest and supported runtime. Automatic rollout follows the
instance and tenant update policies described below.

## Release import and instance automation

An instance administrator can review GitHub client packs under **Agent Installers
& Updates → GitHub releases**. The catalogue is a read-only view of official
releases. Import downloads every runtime in a pack, verifies the source
publication record and SHA256 checksums, adapts the archive to the local
manifest format, and activates the complete local pack together. The source
archive SHA256 and local normalized artifact SHA256 can differ; each is checked
at its own boundary. Importing leaves the currently offered update releases
unchanged. The separate **Approve and publish for deployment** action records
the operator and offers the pack only through existing enabled tenant update
policies. Legacy offline upload remains available, but it publishes immediately
after manifest validation and bypasses GitHub publication verification and the
saved automation policy. Use GitHub import when those checks and the
instance-wide automation controls are required.

If the GitHub list times out with no cached page, the workspace requests
the official release tag matching the installed server. This limited view
retains local releases. Normal import, verification and approval still
apply. If both requests time out, check outbound HTTPS and DNS from the
API to <https://api.github.com>. A timeout cannot establish that a release
was removed.

Automation is instance-wide and starts **off**. Choose 12-hour or 24-hour UTC
checks, then opt in to stable downloads. Prerelease downloads, automatic
publication, and automatic prerelease deployment each require separate choices.
The last attempt, last success, last error and next check are shown in UTC;
**Check now** schedules one check. After a restart, the durable schedule
coalesces missed checks. Only the newest eligible pack per selected channel is
considered. A database lease prevents two API replicas from checking the same
due schedule. Publication rechecks the policy before offering a release, so
turning it off during a download prevents that automatic rollout. Existing
tenant channel settings, disabled releases and suspended agents still apply.
Use the update attempts view to investigate rollout failures. Failed imports
retain their operation status and can be retried from the management page.

The GitHub source is fixed to this repository's official releases. An optional
read-only GitHub token increases API limits; the API instance needs outbound
access to GitHub API and release assets, including through any configured
outbound proxy. Catalogue responses are cached, and GitHub rate limits and
partial publication evidence are shown instead of treating an incomplete pack
as installable. A client receives updates from its NetRatel instance; it does
not need direct GitHub access.

### Controlled update cohort

Publication makes a pack available to the existing enabled tenant policies.
Before publishing a client pack for deployment, record all eligible tenant settings,
target-version pins, enabled agents, suspended/suppressed update states and
existing attempts. Include offline records: they can receive an offer when they
reconnect. The supported operator controls are tenant update policies and global
release enablement. The management API and MCP can resume an agent already
suspended after an update failure; they cannot create an update-only hold for
one agent or push a chosen release to that agent.

Tenant channel, automatic-update enablement and target-version settings affect
every agent in that tenant. Put an independently enrolled disposable canary in
a dedicated tenant when other agents in its current tenant must remain outside
the rollout. Preserve the original agents' identities and history. Disable
automatic updates on excluded tenants through their supported versioned policy
before publishing, or use another already-proven tenant-wide exclusion. A pin
to an older release can still update agents below that version; it does not
freeze each agent at its own current version. Creating a new test tenant alone
does not isolate a shared release catalogue.

Preserve existing update suspensions and use the complete current tenant data
and expected version when saving a policy. Keep the selected canary tenant's
channel and exact candidate pin explicit. Capture authoritative eligibility
readback before **Approve and publish**, and account for scheduled automatic publication
while preparing the cohort. If the available controls cannot bound the shared
instance, use an isolated instance for the update test rather than assuming
that unrelated agents will stay offline.

Observe offer, authenticated claim, verified staging, updater handover,
same-identity readmission, target executable hash, terminal acceptance and result
acknowledgement on the same canary. Compare excluded agents' attempts and
versions before and after. Keep a journal of temporary holds and their intended
final state. Restoring an unpinned prerelease policy while the new pack remains
published expands the rollout; restore it only as part of the owner's intended
deployment. A supported manual recovery installation does not prove this
automatic chain.

### Automatic update routing and recovery

The configured REST origin may be the Web hostname. Web forwards
`/api/v2/agent-updates/releases/{releaseId}/claim` and
`/api/v2/agent-updates/attempts/{attemptId}/result` to the API without rewriting
the path or body. The explicit agent bearer token remains the API's identity;
these calls do not require a browser session. Artifact downloads continue using
the same-origin v1 client-artifact route and retain size, checksum, manifest,
runtime and version verification.

The gateway evaluates the offer on every accepted presence heartbeat (15 seconds
by default). The recovery coordinator retries transport/routing failures only on
a fresh eligible offer after cooldowns of 30, 60, 120, 240 and then 300 seconds.
The 300-second cap continues while eligibility remains; there is no exhausted
budget that suppresses recovery permanently. Withdrawing an offer, disabling
updates, suspending/suppressing the agent, or selecting another release cancels
stale work. Shutdown cancels active work. One reader serializes staging, and a
handover fence prevents another updater launch, including after an uncertain
launch outcome. Invalid artifacts and terminal policy rejection are not staged
again automatically.

Claim retries retain their admission nonce. Progress-report retries resume the
same phase without repeating verified downloads; a failed failure report retains
the original error. Existing authority rules still govern failed pre-activation
attempts, interrupted downloads and five-minute stale-claim recovery. Tenant
enablement, channel and target pins determine eligibility; the client's packaged
channel is advisory. Suspended agents, suppressed releases and incompatible or
older versions remain excluded. Diagnostics identify current/target version,
runtime, release/attempt, stage, safe route template, failure code and retry delay
without logging tokens, nonces, HTTP bodies or download query strings.

For later owner deployment validation, record the eligible catalog offer and its
target version, a successful authenticated claim through Web, verified artifact
staging, updater handover, gateway activation/readmission and confirmation, the
accepted result, and the running executable reporting the target version. An
unauthenticated 401 only proves authentication reachability. Preserve agent ID
and tenant binding throughout.

Already installed beta.2/beta.6 binaries retain their old in-memory offer
suppression; deploying Web alone does not give them coordinator recovery. After
the Web fix is deployed and the route and eligibility are verified, the owner can
restart an affected client service once to clear that suppression and receive a
fresh offer. If a claim response was lost, first inspect the attempt: a fresh
`Claimed` record with a different nonce is fenced for five minutes; wait for that
existing recovery window before restarting. Staged/activating attempts require
inspection of their existing lifecycle rather than clearing records or bypassing
nonce checks. A routing failure before claiming needs no re-enrollment or
identity reset. These are later owner actions, not deployment evidence.

### Recover an enrolled Windows client from a verified archive

The published Windows client archive includes
`updater/repair-windows-client.ps1`. This entry point uses the same protected
transaction as the generated installer, accepts a local archive instead of an
enrollment download, and requires an existing LocalSystem service and protected
`agent.dat`. It preserves the installed API/gateway configuration, enrollment,
tenant binding, administrator suspension, pending update result and delivery
metadata. It does not create another client or report an installation as Accepted.

On the affected Windows host, download the approved Windows archive and
`SHA256SUMS` from the same completed publication. Verify its SHA256 before
extracting the recovery script. Open **Windows PowerShell 5.1 as Administrator**
and use the verified archive's actual local path and checksum:

```powershell
$archive = 'D:\NetRatelRecovery\netratel-client-<approved-version>-win-x64.zip'
$sha256 = '<64 hexadecimal characters from the release SHA256SUMS>'
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $sha256) {
    throw 'Archive does not match the approved publication.'
}
Expand-Archive -LiteralPath $archive -DestinationPath 'D:\NetRatelRecovery\verified-package'
$repair = 'D:\NetRatelRecovery\verified-package\netratel-client-win-x64\updater\repair-windows-client.ps1'
& $repair -ArchivePath $archive -Sha256 $sha256 -Mode Preview
& $repair -ArchivePath $archive -Sha256 $sha256 -Mode Apply
```

The preview validates the existing registration, protected paths, exact archive
checksum, runtime, version and source. It performs no service, file, lock or ACL
write. Apply repeats verification, takes the existing activation lock, retains
the native state bytes below the protected package `failed/repair-state-*`
directory, and uses the installer's guarded service cutover and rollback. Native
result/request/ready/delivery records remain in place for authenticated delivery;
the installer cutover record has a retained predecessor copy. Re-running an
apply preserves the enrollment and uses a new protected transaction. An
administrator-disabled service remains a prerequisite to reconcile separately.

Both the installer and runtime accept only the exact registered NetRatel
service SID, SYSTEM, Administrators and their existing bounded trusted-owner
rules. A different service SID, untrusted writer, unexpected registration or
reparse point remains rejected. The existing `NetRatel_LEGACY_ACL_REPAIR=preview`
and offline `apply` handle only the documented inherited Users-write pattern;
they do not authorize a broad ACL reset. ACL backups remain protected.
Use those modes with the generated installer as a separate operation and clear
the environment variable before invoking archive recovery. Archive recovery
rejects an inherited legacy ACL mode, including during Preview.

For an **automatic progression test**, use the recovery script from the new
archive to recover to a fixed, earlier completed publication, then let the server
offer the new release normally. Pass that earlier archive's checksum, exact
version and source together:

```powershell
& $repair -ArchivePath $earlierArchive -Sha256 $earlierSha256 `
    -PackageVersion $earlierVersion -PackageSourceRevision $earlierSource -Mode Preview
& $repair -ArchivePath $earlierArchive -Sha256 $earlierSha256 `
    -PackageVersion $earlierVersion -PackageSourceRevision $earlierSource -Mode Apply
```

Both metadata overrides are mandatory together and must match the selected
archive. Older-than-installed packages are refused. The supported earlier
package must already contain the result-reader correction required by the
affected installation. Verify the same enrolled identity, actual running hash,
authenticated result acknowledgement or supported conflict reconciliation, and
then the distinct automatic offer/claim/activation/Accepted chain to the newer
release. A repaired service reaching Running proves local startup only.

Enterprise deployment can run the same checked script once as LocalSystem from
a protected local directory. Record the actual execution identity, preserve its
exit status and protected state receipt, and remove only that owned deployment
task afterwards. The archive is protected by release checksum and publication
attestation; this entry point does not claim an Authenticode signature.

### Single-file extraction cache after an update

Managed Windows, systemd Linux and Alpine OpenRC clients reconcile the .NET extraction cache after the updater records acceptance and the client has a matching gateway readiness receipt. The running executable and the previous executable recorded by the updater identify which bundle directories to retain. The client resolves the cache from the running apphost, including an absolute custom `DOTNET_BUNDLE_EXTRACT_BASE_DIR`.

Cleanup touches complete `NetRatel.Client` extraction directories on a protected local filesystem. Active file claims, unrecognized cache identities, linked paths and inaccessible files defer reclamation. Logs report removed directories and allocated bytes. An interrupted cleanup can resume from its accepted receipt. A failed upgrade leaves the cache available for recovery.

macOS, manual archive, console and container installations use their existing external upgrade lifecycle. Cache reconciliation through native update acceptance applies only to the managed Linux and Windows services.

### Repair an older installed Linux updater

An installation from beta.35 or beta.36 can retain an updater that calls
`unzip`, even after installing a newer executable. On minimal Ubuntu this
fails with exit 127 / `unzip: command not found` and gateway
`FailedPreActivation`. The verified incoming archive cannot repair the helper
before the old helper runs. Use the one-time repair below with Python 3
(`sudo apt-get install python3` on Ubuntu, if absent); installing `unzip` is
not required. Stop any scheduled retry while inspecting the failed attempt,
then repair and allow a fresh normal offer. Do not delete attempt state.

The published `v0.1.0-rc.7` Linux updater also rejects a newer prerelease with
the same `0.1.0` core before it can read the candidate package. The generic
Linux client archive now includes `updater/repair-linux-updater.py` for this
one-time installed-script repair. It works with any verified candidate Linux
archive and has no release-version pin. It checks the archive checksum and
manifest, takes the updater's activation lock, saves the installed script,
and atomically replaces only that script while preserving ownership and mode.
It does not install or enroll a Client. The existing agent ID, credential,
tenant and active Client symlink stay intact.

On an affected host, download the approved Linux archive and its release
`SHA256SUMS` from the same completed publication. Verify the checksum before
extracting and running the utility. Confirm the installed updater's path with
`systemctl cat netratel-update.service`; its default is
`/opt/netratel/client/updater/netratel-update.sh`. Then run:

```sh
archive='netratel-client-<approved-version>-linux-x64.tar.gz'
sha256sum --ignore-missing --check SHA256SUMS
sha="$(awk -v name="$archive" '$2 == name { print $1 }' SHA256SUMS)"
test "${#sha}" -eq 64
tar -xOzf "$archive" netratel-client-linux-x64/updater/repair-linux-updater.py > repair-linux-updater.py
sudo python3 repair-linux-updater.py --archive "$archive" --sha256 "$sha"
```

For a nondefault installed updater or state directory, pass `--updater` and
`--lock` with the paths from that host's service configuration. If an update
attempt holds the lock, the utility stops without changing the script. A
repeat against the same candidate reports that the repair is already done.
After repair, approve the candidate through the ordinary instance policy and
verify the update attempt, readmission, agent ID and tenant binding. Keep the
reported backup until that check succeeds; restore it if the replacement
fails before activation. No Client reinstall or re-enrollment is needed.

## Public install links

An authorized operator can generate a time-limited install link for one tenant,
runtime, immutable version and set of install options. The result shows the
script, command and URL; copying, previewing or downloading that same result
does not issue another enrollment code. For Linux or macOS, use the command
shown for that runtime, for example:

```sh
bash -o pipefail -c "curl -fsSL 'https://netratel.example/clients/install/replace-with-issued-token.sh' | bash"
```

For Windows, use the generated PowerShell command:

```powershell
Invoke-WebRequest -UseBasicParsing -ErrorAction Stop 'https://netratel.example/clients/install/replace-with-issued-token.ps1' | Invoke-Expression
```

Inspect or download the script before execution if required by your operating
procedure. Anyone holding an active URL can use its remaining enrollment
allowance. The maximum uses count is **successful enrollments**, not HTTP
fetches: preview, HEAD, GET and retries do not consume a use. The public script
stops being served when the grant expires, is revoked or is exhausted. Revoking
also blocks enrollment from previously downloaded copies while leaving already
enrolled machines intact. Configure a trusted HTTPS public Web origin and the
public API/download origins before generating a link; a missing or unsafe
public URL is reported as a configuration error. Issued scripts are protected
snapshots: a later template or package change does not rewrite an old link or
archive. For recovery, revoke the old link from the management page (or the
management revoke endpoint), confirm the tenant/runtime/origin/options, and
generate a new link. Old packages remain supported until their link expires,
is revoked, or is exhausted; do not edit a capability URL or downloaded script.
Keep capability URLs and generated script contents out of external reverse-proxy
access logs.

## Release workspace and local cleanup

Open **Agent Installers & Updates → GitHub releases**. Search and filter the unified catalogue by channel, runtime and local state. Locally retained imports and manual uploads stay visible even if GitHub discovery is unavailable; an unobserved upstream source is **Unknown**, not proof of removal. **Check upstream source** inspects the exact imported release/tag. Local verification, approval and per-runtime update enablement are separate states.

Expand a version for package checksums, provenance, archive downloads and the existing tenant-bound installer-script dialog. Generating or expanding a row does not issue credentials. The script dialog requires an explicit generation action and retains expiry, use and revocation controls. Enabling an already approved runtime rechecks its actual local archive checksum and keeps tenant rollout policies intact.

**Review all-runtime cleanup** previews owned disk assets and retained history. The optional **Disable all runtime update releases** selection disables every enabled runtime for eligible versions under the admission fence, then deletes their owned files. A blocker rolls that version's disable/delete transaction back. Imports can be cancelled and their worker leases drained; install links can be explicitly revoked; live transfer leases must finish. Tenant pins link to their policy settings and are never silently changed.

For abandoned attempts, inspect the referenced attempt in Activity. An active client's recovery must finish or the client must be deliberately decommissioned through Clients. Only a deleted, disabled and revoked identity qualifies for **Retire authority with unknown outcome**. Supply an audit reason and acknowledge that no successful installation or verified rollback is inferred. The admission state, nonce and result evidence remain, with separate retirement actor/time/reason; all late reports, gateway readmissions and confirmations are rejected.

Select local versions on a page or all filtered local versions when there are at most 100. Selection persists across pages; larger sets must be reviewed in batches or narrowed by filters. The preview lists exact versions and deduplicated owned bytes. Delete eligible versions while blocked selections remain accessible. Pending/Failed cleanup does not claim completed reclamation; retry uses the durable receipt. Deleted versions remain suppressed from automatic re-import until an explicit import. Local purge neither removes GitHub releases nor uninstalls clients.

## Linux disk classification

An updated client reads its own `/proc/self/mountinfo` during normal slow disk collection. It reports bounded optional mount/filesystem/source/backing metadata and genuine collection clocks with exact byte counters. Eligible capacity resources take priority; excluded inventory and truncation remain visible in the authorized Monitoring rule preview. Updating only Web/API cannot classify telemetry from an older native client; update the existing client normally without re-enrollment. See [disk policy and upgrade behavior](../operations/MONITORING.md#disk-inventory-and-resource-policy) for matching grammar, conservative capacity deduplication and non-recovery suspension semantics.

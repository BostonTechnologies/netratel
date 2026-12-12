# Managed Remote Access in Fleet

Use **Remote Assistance** to share an existing desktop with local approval.
**Managed desktop access** shares a previously approved dedicated display.
**Managed Remote Access** signs in through Windows Remote Desktop, even after
a reboot with no user signed in. It can lock the console on a workstation.
Use a test system first. Real Windows acceptance is pending.

## Set up a tenant

1. Deploy the matching [image bundle](../../release/INSTALL.md), including
   migrations, and update the installed Windows Clients. Use the public HTTPS
   Web address configured in branding. The API image includes the browser
   gateway. The Client opens its own local listener connection on demand.
   No technician VPN, inbound site connection, separate agent, Windows account
   designation, enrollment renewal or downloaded RDP file is required.
2. Use Windows management policy to enable Remote Desktop with NLA on the
   intended systems. Keep the RDP listener at TCP 3389, restrict inbound
   connectivity and allow the approved accounts to log on through Remote
   Desktop Services. Review domain deny rights, account policy and licensing.
   Server Desktop Experience and supported Windows 10 and 11 Pro, Enterprise
   and Education editions can host a desktop. Home and Server Core cannot
   provide this workflow. [Windows requirements](https://learn.microsoft.com/en-us/windows-server/remote/remote-desktop-services/clients/remote-desktop-allow-access)
   · [RDS licensing](https://learn.microsoft.com/en-us/windows-server/remote/remote-desktop-services/rds-client-access-license)
3. Sign in with a local NetRatel instance administrator account or OIDC.
   Local login uses configured MFA. OIDC needs recent MFA. If prompted, sign
   in again within five minutes of changing policy or starting access.
4. From **Fleet → Remote Support → Open Remote Support settings**, turn on
   **Managed Remote Access**. Choose the tenant's groups, tags or individual
   devices. Use the tenant-wide option only if every device is approved.
   Exclusions override all matches. Save. Access starts off in every tenant.
   Treat permission to change selected membership or tags as privileged.
5. For a delegated operator, grant **remote-support.access** and
   **remote-support.windows-sign-in** on the approved Clients. For saved
   accounts, select the Windows password profile in Keystore, enable **Managed
   Remote Access**, and choose eligible Clients. Use a profile without a
   job/terminal SID restriction. Assign the Client, selected profile,
   **execution.run-as**, **secret.use** and Windows sign-in on the same role
   grant. No secret reveal permission is needed. Jobs and Terminals never
   implicitly opt a credential into this use.

## Test the two sign-in methods

Choose the device in **Fleet → Remote Support → Managed Remote Access**.
Under **Windows sign-in account**, choose **Enter Windows credentials manually**
or an eligible Keystore profile. Enter a reason. For manual sign-in, click **Connect**
and enter a Windows username and password in the in-app prompt. Use a local
name, DOMAIN\user or a domain user principal name. For a saved profile,
click **Connect**. The API resolves the
selected credential at use time. It never sends the saved password to Web.

Verify desktop input. Use **Disconnect** to close the connection. To sign out
of Windows, use **Start → account → Sign out** inside the remote desktop.
Windows manages disconnected sessions. Reconnect by starting a fresh request.
Verify revocation by excluding the device during a session, then restore the
approved policy. Test rejected credentials and profile rotation, reboot,
concurrent devices, lost API owner and disallowed operator and tenant access.
Verify that Remote Assistance still prompts and dedicated sharing still shows
its local stop indicator. Never include passwords or screens in evidence.

## Diagnostics and deployment

- Update the Client and check its connection if capability is missing.
  After changing Windows policy or the listener certificate, reestablish
  Client presence to refresh its preflight. Windows policy remains authoritative.
- The Client reports the SHA-256 fingerprint of the configured machine
  certificate or the single valid Remote Desktop store certificate. Fix
  missing, expired or ambiguous bindings before connecting. Certificate
  checks and NLA are required.
- The API release image starts Guacamole on loopback even when an older Compose
  file omits the gateway setting. An explicit
  `RemoteSupport__ManagedWindowsSignIn__BrowserEnabled=false` on the API
  overrides this default. Tenant and credential opt-in still apply.
  For the current Compose bundle, setting
  `NETRATEL_BROWSER_RDP_ENABLED=false` and recreating all API replicas
  disables the browser provider. The regular [replica routing setup](CONFIGURATION.md#deployed-replica-acceptance)
  is required in a cluster. A failed owner disconnects its viewers. Wait for
  its lease to expire and issue a new request after Client reconnection.
- Session lifetime uses the tenant limit and operator expiry. A route must
  attach within 45 seconds. The API rechecks authorization approximately
  every three seconds with a ten-second lease. One connection per device,
  32 per tenant and 128 across the deployment are admission ceilings.
  These are not tested workload guarantees. No file, audio or clipboard
  redirection is offered.

[Architecture](../adr/0008-attended-remote-support.md#windows-sign-in-provider)
· [Windows acceptance](https://github.com/BostonTechnologies/netratel/issues/913)

## Troubleshooting a managed Windows connection

In Fleet, **Sign in again** verifies the local NetRatel identity. For OIDC,
**Reauthenticate with MFA** requires the configured identity provider to
report recent MFA. Both return to the selected Client. The subsequent prompt
is for Windows only. Select **Tenants → edit tenant → Secrets & credentials →
Credentials** to manage Keystore profiles. A Jobs or Terminals selection alone
does not authorize Windows sign-in. Save legacy username references again to
pin them. A provider lookup failure offers Refresh. An empty successful lookup
exposes no details about other operators' accounts.

**Fit** follows the available viewport. **Maximize** expands the workspace.
Use **Exit fullscreen** or Escape to leave browser fullscreen. Click inside
the display to return keyboard focus. **Disconnect** stops the connection and
keeps the viewer open. **Reconnect** requests fresh authorization, a new
reservation and a new tunnel. Re-enter the same manual account or confirm
a changed saved profile. Windows determines whether the account resumes its
disconnected session. **End access and close** closes the viewer as well.
Neither button signs out of Windows.

Open **Diagnostics** and record UTC, session ID, outcome and the last received
time. Look up that ID in Session history and in the corresponding API and
Client logs. Compare tunnel attachment, first provider image and end time
with Windows Terminal Services events. On a failed upgrade, verify HTTPS,
origin and replica routing. For a tunnel failure check Client presence and
the current control owner. For listener TLS failure check the certificate
and refresh Client presence. A TLS error alone does not identify the cause.
Session expiration, revocation and lease loss require a new authorized request.
Never collect passwords, keystrokes, transport contents or screenshots.

The browser counts incoming UTF-8 WebSocket payload bytes including protocol
overhead, excluding TLS and socket framing. Rates use elapsed monotonic time.
Updates count display flush acknowledgements with drawing activity. These
cannot establish video FPS, network latency, or Windows input delivery.

## Installed acceptance procedure

Use disposable, authorized machines, synthetic accounts and matching Web,
API and installed Client versions. Record Windows edition, version, policy
limits and replica topology. Keep the listener certificate verified and NLA
enabled. Record results per case, with UTC and correlation IDs only.

1. Use a workstation with an existing session, then a designated workstation
   after reboot before console sign-in, and Windows Server Desktop Experience.
   Repeat with local and domain or UPN accounts where available. Verify the
   console state and check the Windows session ID before and after reconnect.
2. Verify fresh, stale and failed local sign-in separately from fresh, stale
   and missing-MFA OIDC. Confirm the return device and mode. Try manual entry,
   then an explicitly enabled Windows password profile on just one Client.
   Use the scoped role described above without reveal or vault browsing.
   Exclude a second Client, profile and tenant. Verify denial after removing
   the grant, editing the mapping or deleting the profile. Rotate a disposable
   password in Windows and Keystore and verify the next connection uses it.
3. Perform 20 Disconnect → Reconnect cycles per baseline, respecting the
   12 requests per operator per rolling minute limit. Record each connection
   time and outcome. Confirm the previous grant cannot attach, that the
   previous session is terminal, and that provider worker, socket and lease
   counts return to baseline. Try duplicate tabs and an immediate reconnect.
4. Run at least 60 continuous minutes within the approved policy window.
   Alternate ten-minute intervals of static desktop, scrolling, typing,
   animated browser content, video and fullscreen video. At each transition
   record CPU, resident memory, network rate, display updates and last activity.
   Exercise fit, maximize, fullscreen, browser zoom and pointer edges. Require
   zero unexpected disconnects. Use the same target, NLA, certificate, display
   size and workload for any standalone Guacamole comparison.
5. Separately test one rejected password, a controlled certificate mismatch,
   browser refresh, navigation, a temporary network interruption, Windows
   sign-out, access expiry and administrator revocation. Restore each fixture
   before retrying. Require fresh authorization, no silent account switch and
   no service restart. Verify no access after revocation.
6. Repeat with simultaneous authorized Clients, then with separate replica
   ingresses as in [deployed replica acceptance](CONFIGURATION.md#deployed-replica-acceptance).
   Stop a disposable gateway and owner separately. Check fencing and recovery
   after registration and lease expiry. Retest Remote Assistance consent and
   dedicated desktop enrollment, local stop and control separately.

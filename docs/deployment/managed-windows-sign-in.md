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
3. Sign in as an instance administrator with an interactive local or OIDC
   account. To change managed policy, use the lock if prompted. Confirm
   your NetRatel password and any configured MFA locally. For OIDC, sign
   in to the same account through your provider in the new tab, then
   return to the original tab and choose **Save**. The editor keeps your
   draft. The API checks administrator access again and accepts the fresh
   provider confirmation for five minutes on that token for policy only.
   Starting a desktop separately requires recent local verification or a
   recent OIDC MFA claim. Saving policy never starts a connection.
4. From **Fleet → Remote Support → Open Remote Support settings**, turn on
   **Managed Remote Access**. Choose the tenant's groups, tags or individual
   devices. Use the tenant-wide option only if every device is approved.
   Exclusions override all matches. Save. Access starts off in every tenant.
   Treat permission to change selected membership or tags as privileged.
5. To require a saved profile for everyone, first verify an administrator
   can connect with one. Then select **Require a KeyStore credential for
   Windows sign-in** in Remote Support settings and save. This also ends
   active manual connections on the next authorization check. Existing
   tenants continue to allow manual entry until this option is selected.

## Review existing Windows credentials

In **Fleet → Client → Remote Support → Managed Remote Access**, choose
**Use KeyStore credential**. After recent sign-in, an instance administrator
sees all eligible profiles for this Client without an extra role. Expand
**Review unavailable Windows profiles** and choose **Edit profile**, or go
to **Tenants → Edit Tenant → Secrets & credentials → Credentials**.

1. Choose a **Windows password logon** profile. Check the username source,
   domain and password reference. Review and save legacy username references
   to pin the account version. Leave password rotation on the existing vault
   provider. Refresh the picker after making changes.
2. Check **Allowed clients** before enabling **Managed Remote Access**.
   This list is shared by all checked uses. Keep Jobs and Terminals unchanged.
   If only a subset should be eligible, or the account has a SID restriction,
   use **Create separate profile** with the approved references and just the
   intended Windows Clients. Leave the original restriction in place.
3. Enable **Managed Remote Access** and choose **Save credential profile**.
   Enabling Jobs or Terminals alone never opts the profile in. Verify the
   Client reports Windows and that the referenced providers are enabled.
   A picker entry confirms the mapping. Access to the provider, current
   secret versions and the Windows logon are checked at connection time.
4. For a vendor, add the test account to the correct tenant. Grant Fleet
   visibility for the selected Clients. On **one role assignment** select
   the authorized Clients and the exact credential profiles, with
   `remote-support.access`, `remote-support.windows-sign-in`,
   `execution.run-as` and `secret.use`. Review the effective assignment
   scope. An all-credentials selection does not designate a specific profile.
   No vault browsing, management or password reveal permission is needed.

## Test the two sign-in methods

In **Fleet → Client → Remote Support → Managed Remote Access** choose
**KeyStore credential → Choose credential**, search by display name,
select one entry and choose **Apply selection**. Enter
a reason and choose **Connect**. Confirm the Windows desktop opens without
a password prompt. Verify the OS identity on the disposable target. Do not
record the username or the contents of the screen. If the profile changes,
refresh and explicitly select the current mapping.

Where permitted, choose **Manual sign-in**, enter a
reason and click **Connect**. Enter a Windows username and password in
the in-app prompt. Use a local name, DOMAIN\user or a domain user principal
name. A failed saved sign-in never switches to manual automatically.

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
  Validate capacity with the intended load. Files, drives, desktop audio
  return and reverse clipboard remain blocked. [Inbound plain text and
  operator microphone](../operations/remote-support-input-and-voice.md)
  require independent grants and disabled-by-default policies. Select **Use my
  microphone** before sign-in. A change of redirection requires a new connection.
  Starting or stopping local capture on an opted-in connection preserves the desktop.

[Architecture](../adr/0008-attended-remote-support.md#windows-sign-in-provider)
· [Windows acceptance](https://github.com/BostonTechnologies/netratel/issues/913)

## Troubleshooting a managed Windows connection

In Fleet, use the lock beside the recent sign-in requirement. For a local
account, enter your current NetRatel password and any required second
factor. Cancel leaves the launcher open. A successful verification rotates
the protected ticket for the same account, refreshes access and reloads
the selected Client. OIDC redirects through the configured identity provider
for recent MFA and returns to the selected Client. Choose **Connect**
explicitly after verification. The subsequent manual prompt is for Windows only. Select **Tenants → edit tenant → Secrets & credentials →
Credentials** to manage Keystore profiles. A Jobs or Terminals selection alone
does not authorize Windows sign-in. Save legacy username references again to
pin them. A provider lookup failure offers Refresh. An empty successful lookup
exposes no details about other operators' accounts.

**Streaming quality** changes live on supported native sharing sessions.
Windows sign-in starts on **Automatic**. Choose a different setting in the
viewer and use **Apply and reconnect**. This disconnects the
current session and requests a new authorized connection. Manual credentials
must be entered again. Windows can negotiate a different size. Check the
resolution in Diagnostics.

| Profile | Windows sign-in request |
| --- | --- |
| Automatic | Available viewport within 800 × 600 to 1920 × 1080, 32-bit color |
| Low bandwidth | 1280 × 720, 16-bit color, graphics pipeline disabled |
| Balanced | 1600 × 900, 32-bit color |
| High clarity | 1920 × 1080, 32-bit color, lossless Guacamole encoding |

Lower color depth can introduce banding. Lossless encoding can increase
traffic substantially on moving images. No profile guarantees a bitrate.

**Fit** follows the available viewport. **Maximize** expands the workspace.
Use **Exit fullscreen** or Escape to leave browser fullscreen. Click inside
the display to return keyboard focus. **Disconnect** stops the connection and
keeps the viewer open. **Reconnect** requests fresh authorization, a new
reservation and a new tunnel. Re-enter the same manual account or confirm
a changed saved profile. Windows determines whether the account resumes its
disconnected session. **End access and close** closes the viewer as well.
Neither button signs out of Windows.

The API waits for a one-use Client grant and local listener readiness before
it starts provider sign-in. Only a still-unclaimed offer can expire and be
withdrawn for one fresh offer after 150–350 ms. The same 30-second setup
budget applies. The gateway rechecks the lease, presence epoch, authorization,
policy and exact profile revision. A claimed offer, ambiguous outcome,
certificate failure or authentication error cannot trigger another submission.
If sign-in is rejected, check Windows logs for account restrictions and Remote
Desktop logon rights. A working Terminal credential alone cannot prove those
rights. A transport error before first display leaves the sign-in result unknown.

**Automatic tunnel retries** counts replacement offers. **Manual reconnects**
includes applying a new quality setting. **First display** measures time from
WebSocket open to the first flushed desktop drawing. In API telemetry, the
count of `netratel.remote_support.v3.windows_stage_elapsed` observations at
`provider_submission` counts attempted writes of the Guacamole connect
instruction. Correlate with Windows events for actual OS authentication.
The provider may reject the certificate before Windows checks the password.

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
2. Prepare two tenants, two Windows Clients in the first tenant and one in
   the second. As an instance administrator, verify three existing Jobs and
   Terminal profiles appear under Review until explicitly approved. Keep a
   fourth enabled profile outside the vendor grant. Enable the three for
   the first Client. Connect with each and confirm the intended Windows
   identity. Repeat from a separate vendor browser session with only the
   first Client and three profiles assigned. Verify the fourth profile and
   other Clients are absent, including from search. Check that the vendor
   cannot view exclusions. Enable the saved-only policy, confirm that
   manual entry is disabled for both users and retry a saved login.
   Verify fresh, stale and failed local sign-in separately from fresh, stale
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
   size and workload for any standalone Guacamole comparison. Repeat the
   same static, scrolling, typing and video sample for each quality. Verify
   Restore and diagnostics in each layout, including portrait and zoom.
   Check Terminal → Change execution context on a wide and a narrow screen.
   Confirm successful fresh switches, failed-switch recovery and a Jobs run
   with the original profile.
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

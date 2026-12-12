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

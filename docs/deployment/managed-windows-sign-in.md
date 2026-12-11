# Managed Windows sign-in provider lab

The source gateway under `tools/managed-sign-in-gateway` uses RDPGW's RD Gateway
protocol implementation. A native Remote Desktop Connection client negotiates
the gateway over TLS. The gateway passes the channel to NetRatel API over
mutually authenticated HTTPS, and API passes it to the already connected
NetRatel Client. The Client opens the local Windows Remote Desktop listener.
A native Windows credential prompt and NLA perform the Windows sign-in, even
when nobody is signed in. The password stays in that exchange. The intended
Fleet launch supports NetRatel's local accounts. The
transport and host preflight are available for standalone verification. Fleet
reports the provider as unavailable while grant issuance, current operator
authorization and Windows session binding are pending.
[RDPGW](https://github.com/bolkedebruin/rdpgw) ·
[Remote Support architecture](../adr/0008-attended-remote-support.md#windows-sign-in-provider)

## Provision the Windows targets

In Proxmox, create disposable guests for supported Windows Server Desktop
Experience and a dedicated Windows 11 Pro, Enterprise or Education workstation.
A supported Windows 10 Pro, Enterprise or Education installation needs applicable
servicing coverage. The workstation must tolerate the remote session locking or
changing the physical console. Windows Home and Server Core are outside this GUI
pilot. Confirm the effect on the actual display before enrolling a dedicated
workstation whose display is operationally important.

For a Server lab using the RD Session Host role, run the following in elevated
Windows PowerShell on the Server guest, then restart if Windows requests it.

```powershell
Install-WindowsFeature RDS-RD-Server -IncludeManagementTools
```

Configure an activated RD Licensing server and the CAL mode appropriate to the
lab. Set **Use the specified Remote Desktop license servers** and **Set the
Remote Desktop licensing mode** under **Computer Configuration → Administrative
Templates → Windows Components → Remote Desktop Services → Remote Desktop Session
Host → Licensing**. Apply the appropriate RDS CALs for the Server deployment and
check licensing with **RD Licensing Diagnoser**. The RDPGW transport does not
replace Windows, Server or RDS licensing. [RDS roles](https://learn.microsoft.com/en-us/windows-server/remote/remote-desktop-services/rds-roles) ·
[RDS CALs](https://learn.microsoft.com/en-us/windows-server/remote/remote-desktop-services/rds-client-access-license)

Workstation targets use the Windows edition's built-in Remote Desktop host and
are subject to its remote-use license terms. Use a private lab VLAN. Give each
guest a stable Windows computer name or DNS name and a trusted RDP listener
certificate matching that name. In **Settings → System → Remote
Desktop** or **Server Manager → Local Server**, enable Remote Desktop with NLA.
Keep TCP 3389 inaccessible from outside the Windows device. The NetRatel Client
opens the listener over IPv4 loopback, so the gateway needs network access to
the NetRatel authority only. At the Windows guest set **Allow log on through Remote
Desktop Services** to the lab account approved for that device. Verify effective
local or domain policy, including deny rights and disconnected-session limits.
[Windows Remote Desktop requirements](https://learn.microsoft.com/en-us/windows-server/remote/remote-desktop-services/clients/remote-desktop-allow-access)

In elevated Windows PowerShell on each enrolled lab guest, from the directory
containing the installed candidate Client, run the checks below. Repeat after a
reboot with no interactive user, for example through the lab hypervisor guest
execution facility. This probe checks local edition, listener settings, NLA and
the TCP listener. Record the provider, effective account rights, actual TLS/NLA
and session behavior as separate cases.

```powershell
.\NetRatel.Client.exe --check-managed-sign-in-host
Get-CimInstance -ClassName Win32_TSGeneralSetting -Namespace root\cimv2\TerminalServices -Filter "TerminalName='RDP-tcp'" |
    Select-Object TerminalName, UserAuthenticationRequired, SecurityLayer
Get-NetTCPConnection -LocalPort 3389 -State Listen
```

`rdp_host_configuration_ok` means the preflight can see the listener and required
settings. A blocked check returns a reason such as `rdp_unsupported_windows_edition`,
`rdp_nla_required` or `rdp_listener_unavailable` and exits with code 2. The probe
reads settings and leaves policy under the Windows administrator's control.
An instance administrator can also view the preflight in Fleet under Managed
Windows sign-in. The Client publishes the observation when it establishes its
authenticated presence connection. Refresh the connection after a Windows
configuration change to publish a new observation.

## Build and configure the gateway adapter

On a disposable Linux gateway on the private lab network, install Go 1.27.5 or a
later supported patch. From the NetRatel checkout run the
following commands in the gateway project directory. The gateway is an optional
source build. [Go downloads](https://go.dev/dl/)

```bash
cd tools/managed-sign-in-gateway
go test -race ./...
go build -trimpath -o /var/tmp/netratel-managed-sign-in-gateway .
```

Provision a server certificate for the gateway DNS name. Have the lab CA issue
a dedicated client-authentication certificate for this gateway and trust it at
the private authority only. Put private keys in files readable only by the
gateway process account. Store the following configuration on the gateway,
replacing the synthetic names and paths with the designated lab values.

```json
{
  "Listen": "192.0.2.10:443",
  "GatewayCertificate": "/etc/netratel-rdp/gateway.pem",
  "GatewayKey": "/etc/netratel-rdp/gateway-key.pem",
  "AuthorityURL": "https://authority.lab.example/internal/managed-windows-sign-in",
  "AuthorityCA": "/etc/netratel-rdp/authority-ca.pem",
  "AuthorityCertificate": "/etc/netratel-rdp/client.pem",
  "AuthorityKey": "/etc/netratel-rdp/client-key.pem"
}
```

```bash
/var/tmp/netratel-managed-sign-in-gateway /etc/netratel-rdp/gateway.json
```

The private authority listener needs trusted TLS with client certificates and
HTTP/2. The API transport is available on the configured
`RemoteSupport:ManagedWindowsSignIn:AuthorityPort` when the feature is enabled
and the caller's certificate matches `GatewayCertificateSha256` in the same
section. Fleet-to-RDP launch requires the authority operations below and native
OS-session binding. The Go race tests use a disposable TLS fixture. Run
Windows authentication against the configured host when that integration is
available.

| Authority operation | Request and success response |
| --- | --- |
| `HEAD /health` | HTTP 204 only when the private authority can adjudicate grants. The gateway's `GET /health/ready` responds 204 on this result and 503 on failure. |
| `POST /claim` | JSON `grant`, gateway-generated `connection` GUID and exact `target` computer or DNS name with port 3389. Atomically consume the grant only when its current tenant, Client, operator and device approval authorize the target. Return `session` GUID and `validForSeconds` from 1 to 10. |
| `POST /renew` | JSON `session` and `connection` GUIDs. Require the same fenced connection, current operator, current Client and enrollment, and a matching OS logon once bound. Return the same session GUID and a bounded lease. |
| `POST /disconnect` | JSON `session` and `connection` GUIDs. Record transport closure for the matching lease and return HTTP 204. Disconnected access expires even if this callback cannot reach the authority. |
| `POST /transport` | HTTP/2 duplex byte stream with `X-NetRatel-Sign-In-Session` and `X-NetRatel-Sign-In-Connection` GUID headers. Consume the claimed transport once and require the exact current Client connection. The stream closes when the lease expires or the Client disconnects. |

The native client should receive an `.rdp` launch file as a download after
authorization. Use `gatewaycredentialssource:i:5` with a 32-byte base64url PAA
grant in `gatewayaccesstoken`, the exact approved Windows name in `full address`, and
the gateway name in `gatewayhostname`. The destination name verifies the Windows
certificate and binds the grant to the selected device. Require gateway and destination
certificate validation and enable CredSSP. Pass the Windows password only to
the OS authentication prompt. Disable RDP reconnection using stale grants.
The adapter accepts the WebSocket transport on `/remoteDesktopGateway/` with
eight concurrent connections and an 8 MiB client-to-gateway input limit per
connection. Verify the selected Windows Remote Desktop Connection client supports
this transport and confirm the input limit with the pilot workload in the lab.

Once the authority and exact Windows logon binding are available, follow the
managed access owner-lab acceptance in the deployment configuration guide.
Record Windows sign-in from a logged-out server, a logged-out workstation and
actual desktop input. Verify disconnect, End access, Windows Sign out, automatic
expiry, revocation, abrupt owner loss and provider interruption against the same
bound Windows session. Observe other sessions locally to confirm they remain
available. [Deployment configuration](CONFIGURATION.md#managed-access-availability) ·
[Acceptance tracker](https://github.com/BostonTechnologies/netratel/issues/913)

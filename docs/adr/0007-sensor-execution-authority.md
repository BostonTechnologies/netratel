# ADR 0007 Sensor execution authority

## Threat model

Sensor definitions delegate recurring network access. A tenant operator can supply target names, methods, assertions, and credential references. DNS responses, redirects, endpoint content, and returning Clients are untrusted inputs. A compromised operator or endpoint could otherwise use the server or Client as a proxy, reach a management interface, send credentials to another origin, or submit false health observations.

## Definition and target admission

- Read, manage, and run permissions are distinct. Only a privileged target-policy operator can approve a destination. A policy belongs to one tenant and identifies one server or exact Client plus protocol, canonical host, and port. There is no default target approval.
- Private access requires explicit CIDRs within RFC 1918 or IPv6 unique local ranges. Loopback, link-local, metadata, special-use, transition, and multicast destinations are denied. Deployment configuration can additionally deny control-plane hostnames and networks. Apply these restrictions to the literal address, every address in a DNS answer used for a connection, and the exact resolver used by DNS probes.
- A DNS query uses the exact approved numeric resolver and the approved query name. The resolver is the only connection destination. New definitions pin the resolver address to prevent a policy edit from silently changing execution.
- An instance administrator can explicitly approve a Server check for the configured public Web hostname. This grants public-address ICMP echo or TCP/TLS to the exact configured listener port, with API and gateway listeners excluded. The deployment's explicit host and address protections continue to apply. The permission and approval are still scoped to the selected tenant.
- HTTPS uses system trust and hostname verification. HTTP URL user information, query strings, fragments, unsafe schemes, proxy configuration, and automatic redirects are excluded. An explicitly enabled redirect stays on the same origin and requires a fresh policy check. Repeat-safe POST requires operator acknowledgement and an approved exact path. Redirect and automatic replay are disabled for POST.
- Authentication requires a tenant keystore reference and a policy binding that reference and authentication kind to an exact HTTPS path. The executing authority must still have permission to use the reference. Apply auth only at its approved origin and path. Persist reference metadata in the definition and keep the resolved value in execution memory. Probe results contain fixed failure codes and bounded typed measurements. Discard response bodies after assertion evaluation and exclude them from traces, logs, audit, history, and incident templates.

## Runtime boundaries

Server and Client execution enforce the same normalized target and address restrictions. The dialer uses a checked numeric address and preserves the approved hostname for TLS. Resolve and check each new connection, reject a mixed allowed and denied answer set, and bound connection attempts. Execute fixed probe types without scripts or elevated OS privileges. Apply payload, response, answer, time, and concurrency limits at the owning boundary.

Server-side authority controls poll admission and results. Assign a Client poll only to its exact authenticated connection and tenant after checking capability and current resource authority. Validate the poll ID, lease, definition revision, and connection epoch at receipt. Ignore duplicates, late results, and results for retired or reconfigured definitions. An interrupted lease becomes Unknown after its deadline. Schedule the next eligible slot without replaying a potentially dispatched request.

Register probe execution only after the network policy and executor tests have passed review. Use controlled fixtures for approval, revocation, address classification, DNS selection, redirects, policy denial, and credential redaction.

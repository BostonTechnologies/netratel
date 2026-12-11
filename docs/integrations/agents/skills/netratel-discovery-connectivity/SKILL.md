---
name: netratel-discovery-connectivity
description: "Connect a harness to NetRatel and distinguish MCP discovery, authorization, server health and target availability."
metadata:
  version: "1.1.0"
  subagent: netratel-connection-investigator
---

Use the selected NetRatel connection and the user-authorized tenant or target. Check the live tool catalog and operation schema. Start with read-only evidence, and follow a separately approved change workflow when the user expressly requests a mutation.

- Use the supplied canonical HTTPS MCP resource and approved auth mode. A LocalCredential installation uses an HTTP MCP-purpose bearer. OIDC uses the configured issuer, audience and scopes. Native stdio connects using a dedicated API profile.
- Initialize and list tools. Read `netratel_capabilities/status`, then use `schema` with the exact tool and operation. Compare the loaded definitions with the catalog after a supported reconnect when they diverge.
- Use `netratel_auth/status` for authentication facts. Use `netratel_health/get` if available for host/API health. Read one permitted business operation to verify tenant access. A missing operation can indicate transport, build or policy.
- Keep read-only diagnostics distinct from dispatch of a configured connectivity test. Return the selected environment, timestamps, safe error and correlation when a prerequisite is missing.

Provide the connected transport, host and catalog evidence, auth outcome and first authorized read. Describe any separately observed API or target availability failure.

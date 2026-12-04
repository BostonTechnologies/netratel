---
title: Agent downloads and onboarding
description: Install the NetRatel skills, specialist agents and MCP connection for your harness.
---

Ask your NetRatel operator for the canonical HTTPS `/mcp` URL, the permitted tenant or Clients, and the authentication method. Use a distinct credential for this consumer. Start with discovery and one bounded, tenant-scoped read.

## Downloads

| Package | Contents |
| --- | --- |
| [NetRatel skills and subagents](https://netratel.bostec.co.za/downloads/agents/netratel-agent-assets.zip) | Ten portable skills, ten NetClaw agent definitions, and HTTP, CLI and stdio setup examples. |
| [NetRatel for Codex](https://netratel.bostec.co.za/downloads/agents/netratel-codex-plugin.zip) | Codex plugin manifest, skills, templated HTTP MCP config and ten installable Codex agent TOML files. |
| [NetRatel for Claude Code](https://netratel.bostec.co.za/downloads/agents/netratel-claude-plugin.zip) | Plugin manifest, skills, ten native agents and configurable HTTP MCP. |
| [SHA-256 checksums](https://netratel.bostec.co.za/downloads/agents/SHA256SUMS) | Verify the ZIPs before installing. |

NetClaw can load the supplied skills and subagents from its native directories or from an operator-managed SkillServer. A generic MCP client can use the same remote server with a local copy of the skill files. For a stdio-only client, choose a native stdio server with an explicit API profile or the HTTP-to-stdio bridge as appropriate.

## Connect and verify

1. For **LocalCredential** mode, the NetRatel operator issues an **HTTP MCP** purpose credential bound to the exact URL and scope. Store it in your harness's supported secret mechanism and send it as an Authorization bearer. For **OIDC** mode, use the operator's provider and the MCP resource as the audience with the correct scopes. Automated OIDC sign-in depends on the harness and provider configuration.
2. Review the target and requested permissions in [Integration credentials](https://netratel.bostec.co.za/docs/integrations/credentials/). Confirm the required tenant and operation policy. Keep the HTTP MCP ingress credential separate from any API-purpose CLI or native stdio credential.
3. Initialize MCP and list tools. Check `netratel_capabilities/status`, then inspect the schema of the planned read. A loaded tool and an authenticated transport indicate discovery. Verify the selected tenant and scope through the approved read.
4. For monitoring access, try `netratel_monitoring/metrics_status` or `netratel_sensors/summary` with the authorized tenant ID. Record the result before enabling any other operation. Review credentials and policy separately for any later write access.

See [HTTP MCP](https://netratel.bostec.co.za/docs/integrations/http-mcp/), [stdio MCP](https://netratel.bostec.co.za/docs/integrations/stdio/), [Operator policies](https://netratel.bostec.co.za/docs/integrations/operator-policies/) and [NetClaw integration](https://netratel.bostec.co.za/docs/integrations/netclaw/).

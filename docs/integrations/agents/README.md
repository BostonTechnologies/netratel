# NetRatel agent onboarding

This bundle provides ten agent skills and ten specialists for an operator-approved NetRatel connection. Start with [HTTP MCP setup](../../mcp-http/setup.md) and [scoped operator policies](../../mcp-http/authentication.md). To connect through an API-purpose local profile, use the [CLI and stdio guide](../CLI_AND_MCP.md).

## First connection

1. Obtain the exact HTTPS `/mcp` URL, approved tenant or Client scope and authentication mode. The NetRatel operator reviews one consumer's grants, matching policies and expiry before issuing access.
2. In LocalCredential mode use an HTTP MCP-purpose bearer bound to that URL. In OIDC mode use the configured issuer, audience and scopes. Follow the harness's credential storage and setup. Native CLI/stdio use a separate API-purpose credential and isolated profile.
3. Initialize and list tools, then run `netratel_capabilities/status`. Inspect the planned read with `netratel_capabilities/schema`. Verify the exact authorized tenant with one approved operation. For example, use `netratel_sensors/summary` with `{"tenantId":7}` under `request` when sensor observation is granted. Replace `7` with the real authorized tenant ID.
4. Verify a returned result and report data freshness. Inspect current application grants, owner authority and operation/target policy separately if discovery succeeds but the business read fails.

## Build the downloads

```sh
python3 docs/integrations/agents/build_bundles.py --output /absolute/output/directory
```

The command creates three deterministic ZIPs and a `SHA256SUMS` file. It reads the version from skill metadata. Source definitions remain under `skills/` and `subagents/`. The [site handoff](SITE-HANDOFF.md) lists the pages, their review evidence and the publication checks.

The [capability map](capability-matrix.md) links agent workflows to their documented product surfaces.

| ZIP | Installation |
| --- | --- |
| `netratel-agent-assets.zip` | Use the portable Agent Skills and NetClaw Markdown agents. The archive includes a setup README. |
| `netratel-codex-plugin.zip` | Point Codex at the extracted local marketplace. Configure the HTTPS URL before installing. Install the supplied TOML agent files into a Codex agents directory if you want the specialists. |
| `netratel-claude-plugin.zip` | Load the plugin directory in Claude Code, then configure the MCP URL and bearer through plugin settings. Its `agents/` definitions load as plugin agents. |

The packages describe the existing NetRatel MCP server and reference the operator's deployment. Release binaries and credentials are delivered by their existing channels. Managed publishing and organization distribution have separate harness workflows.

[Codex MCP setup](https://learn.chatgpt.com/docs/extend/mcp) · [Codex subagents](https://learn.chatgpt.com/docs/agent-configuration/subagents) · [Claude Code plugins](https://code.claude.com/docs/en/plugins/manifest-reference) · [NetClaw skill server](https://netclaw.dev/skills/skill-server/)

# Install the NetRatel agent bundle

The archives are independent of the NetRatel product version. Check the tools and schema on your selected host before handing a workflow to a specialist.

## NetClaw and other Agent Skills clients

Place the `skills/netratel-*/` folders into the chosen Agent Skills discovery directory. For a local NetClaw install, use `~/.netclaw/skills/` and copy `subagents/netratel-*.md` to `~/.netclaw/agents/`. If the operator manages a NetClaw SkillServer, use its versioned skill and subagent publishing flow, then sync the configured feed. A Team or Personal session can spawn a custom NetClaw agent. Configure the MCP connection separately in the harness.

## Codex plugin

1. Extract the ZIP to a directory you control. In `plugins/netratel/.mcp.json`, set the consumer's exact canonical HTTPS URL, including `/mcp`. The shipped `example.com` URL is illustrative.
2. For LocalCredential mode, supply the bearer through `NETRATEL_MCP_BEARER_TOKEN` in the Codex host process environment. For OIDC, remove `bearer_token_env_var` from the copied configuration and complete the provider's supported MCP login. Keep credentials out of both JSON files.
3. In a Codex CLI with local plugin marketplace support, run `codex plugin marketplace add /absolute/path/to/extracted-directory` and `codex plugin add netratel@netratel-local`. The directory contains `.agents/plugins/marketplace.json`. Refresh or re-add the marketplace if an installed copy still has a previous configuration.
4. To enable the optional specialists, copy the TOML files from `codex-agents/` to the project's `.codex/agents/` or your user's `~/.codex/agents/` and start a new session. The plugin manifest registers skills and MCP. Codex loads the agent TOML files from its documented agent directories.
5. Confirm the current MCP server and tools with `/mcp` in Codex. Verify discovery and one approved tenant read.

For direct MCP setup on a Codex host, instead of setting up the plugin's MCP instance, add a server with the Settings UI or this host configuration:

```toml
[mcp_servers.netratel]
url = "https://netratel.example.com/mcp"
bearer_token_env_var = "NETRATEL_MCP_BEARER_TOKEN"
```

Choose one active connection alias per environment to keep agent targeting unambiguous.

## Claude Code plugin

Extract the Claude archive and run `claude --plugin-dir /absolute/path/to/extracted-directory`. In plugin settings provide the canonical URL and the LocalCredential bearer. The token field is declared sensitive. The `agents/` Markdown is part of the plugin and can route to its skills. A workspace administrator may require a supported marketplace before enabling a plugin on a managed client.

For an external OIDC deployment, register the remote server using the harness's OAuth-capable MCP setup and use the standalone skills and agents. Check OAuth compatibility for your provider before relying on interactive or unattended login.

## CLI, native stdio and the HTTP bridge

Download the matching NetRatel tooling from the product release. Follow the [CLI and MCP guide](https://github.com/BostonTechnologies/netratel/blob/main/docs/integrations/CLI_AND_MCP.md) to set up CLI and native stdio with a private API-purpose profile. Use the absolute `NETRATEL_MCP_CONFIG` file path for native stdio and verify JSON-RPC on stdout. For a stdio-only harness that needs the HTTP MCP server, use the [HTTP-to-stdio bridge](https://github.com/BostonTechnologies/netratel/blob/main/docs/integrations/http-mcp-bridge.md) and its isolated HTTP profile.

## Acceptance

Call `netratel_capabilities/status` and check that the returned host matches the approved environment. Inspect the exact schema, then run one bounded tenant-scoped read that the operator approved. An agent observing metrics should report source and window, freshness, coverage and any gap. An agent observing sensors should report the exact sensor, interval, availability and coverage.

Credentials, OAuth tokens, endpoint access and target policies are created or approved by each deployment's operator. A plugin installation carries workflow instructions and an MCP configuration.

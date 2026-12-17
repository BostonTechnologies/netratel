---
title: REST API and MCP reference
description: Find the grouped Scalar API reference and verify the exact MCP contract on your deployment.
---

Open `/api/docs/` on your NetRatel origin to browse the grouped Scalar API reference when enabled. Find the resource group, choose the API version and review the request fields and permission requirements against the server you will call.

For an MCP consumer, list native tools after connecting. Call `netratel_capabilities/status` for the server's release identity and catalog fingerprint. Call `netratel_capabilities/schema` with `request.tool` and `request.operation` for the exact closed input and requirements. You can use these discovery reads before requesting business access.

If a client caches a different catalog, reconnect it through its supported controls and compare the loaded tools again. Use the selected server's return values and the actual operation's receipt as evidence of execution.

[HTTP MCP](https://netratel.bostec.co.za/docs/integrations/http-mcp/) · [Agent downloads and onboarding](https://netratel.bostec.co.za/docs/integrations/agents/)

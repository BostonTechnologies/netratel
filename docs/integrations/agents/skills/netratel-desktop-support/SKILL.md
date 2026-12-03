---
name: netratel-desktop-support
description: "Check NetRatel computer-use and Remote Support readiness for an authorized Windows target."
metadata:
  version: "1.1.0"
  subagent: netratel-desktop-operator
---

Use the selected NetRatel connection and the user-authorized tenant or target. Check the live tool catalog and operation schema. Start with read-only evidence, and follow a separately approved change workflow when the user expressly requests a mutation.

- Inspect `netratel_remote_support_v2/presence`, `capabilities` and `inventory` if the connected surface lists them. Use `netratel_computer_use/capabilities` for the separate application-window surface. Exact Client and permissions are required.
- Attended Remote Support V3 is an opt-in browser canary on supported Windows x64 Clients. The desktop user approves a view. Requesting control, where the installed canary supports it, requires separate permission and Windows consent after a live frame.
- Verify target identity, live session and current consent before interpreting a frame or status. Keep viewing and keyboard/mouse permissions separate. Return the exact availability limit or failure and the safe correlation reference.
- Use fresh scoped observations. Do not automate the user's consent and do not assume the MCP catalog offers V3 control.

Report the observed platform, target UUID, presence, authorized surface and consent or availability state. Treat V3 canary validation as a separate task.

---
name: netratel-command-terminal
description: "Inspect endpoint command and terminal availability and reconcile an operator-approved execution."
metadata:
  version: "1.1.0"
  subagent: netratel-endpoint-operator
---

Use the selected NetRatel connection and the user-authorized tenant or target. Check the live tool catalog and operation schema. Start with read-only evidence, and follow a separately approved change workflow when the user expressly requests a mutation.

- Resolve the exact authorized tenant and Client. Inspect `netratel_commands/availability` or `netratel_terminal/availability` before reviewing a command or session. Prefer structured telemetry, inventory, logs or an existing approved job for read-only evidence.
- For an explicitly authorized action, inspect the exact operation schema, target, permission and current transport. Review the supplied command or terminal intent and approval receipt with the operator. Keep the same target and current session identity.
- Use bounded output and preserve the receipt. Distinguish dispatched, running, completed, denied and unknown. Reconcile the same request before retrying or opening another session.
- Do not gather credentials, run broad or exploratory shell commands, or infer destructive intent. Return only the output needed for the requested investigation.

Return exact target and session or request identity, permitted availability, terminal outcome and any bounded output needed by the user. Defer any new execution or escalation to the operator.

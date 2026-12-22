---
name: netratel-access-governance
description: "Review a NetRatel integration credential, operator policy, tenant scope or exact operation admission."
metadata:
  version: "1.1.0"
  subagent: netratel-access-administrator
---

Use the selected NetRatel connection and the user-authorized tenant or target. Check the live tool catalog and operation schema. Start with read-only evidence, and follow a separately approved change workflow when the user expressly requests a mutation.

- Start with `netratel_auth/status` and discovery on the selected connection. External OAuth scope, configured application grants, owner authority, operator policy and current target admission each answer a different question.
- On builds with the target review workflow, review **Server access** and per-tenant base policies during credential creation or editing. Bind an HTTP MCP-purpose credential to the exact HTTPS MCP URL, reviewed tenant or Client set, approved operations and expiry. CLI and native stdio use their separate API-purpose authorization.
- Inspect `netratel_access/credential` or the caller-owned reviewed `receipt` when available. Use the exact operation and tenant/Client. The current assertion can describe just the inspection operation. A policy-only evaluation does not establish admission for the business call.
- Never relay credential material or expand a scope to clear a denied read. For authorized edits, use the published review/confirmation flow, preserve exact selector/revision and verify the owner-scoped result. An existing expiry or unrelated grant belongs to its own review.

Deliver the credential purpose, reviewed scope, observed admission, expiry, and any denied or unverified prerequisites. Use scoped discovery before any access review. Return proposed changes for the owner's approval.

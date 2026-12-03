---
title: Attended Windows remote support
description: Understand the opt-in preview for a consented Windows desktop view and separate control.
---

The Remote Support V3 preview is for a designated tenant and matching API, Web and Windows x64 Client builds. It requires the configured canary setup and a signed-in Windows session. From the Client card, choose the intended desktop and request viewing. The person at the selected Windows desktop approves viewing and can end it with **Stop sharing**. End the viewer when the work is complete.

An eligible control canary also offers **Request control** after a live frame arrives. Control uses a separately enabled tenant, the `remote-support.control` permission, and separate Windows consent. **Release control** or **Stop control** returns the session to viewing. Follow the deployment's canary guide for the supported topology and remaining acceptance areas.

Agent tools may expose [computer use](https://netratel.bostec.co.za/docs/guides/computer-use/) and V2 readiness. Treat the attended V3 browser workflow as a separate capability. Check your server catalog before attributing an operation to MCP.

[Configuration and canary requirements](https://github.com/BostonTechnologies/netratel/blob/main/docs/deployment/CONFIGURATION.md)

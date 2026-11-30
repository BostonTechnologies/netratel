# API reference verification

The baseline is commit `dbb04dd878c66e8da70c17f9b7b398beb071bafb`. Both captures used a Release build, the repository's disposable PostgreSQL API fixture and the actual Web proxy. The baseline and candidate were each run in Production and Development. The browser captures use a synthetic loopback instance. [Issue #866](https://github.com/BostonTechnologies/netratel/issues/866)

| Capture | Paths | Operations | Schema definitions | Before top-level tags | After navigation |
| --- | ---: | ---: | ---: | ---: | --- |
| Production | 604 | 670 | 454 | 93 | 13 groups, 63 tags |
| Development | 632 | 702 | 464 | 99 | 13 groups, 64 tags |

The [operation audit](operations.csv) records every documented method and path, its stable operation ID, prior operation tag, canonical tag, group, and the ApiExplorer template and endpoint module. The 32 Development-only operations appear under **Development Operator Tools** in Development. Bootstrap-only and behind-the-gateway contracts keep their existing visibility. The SignalR hubs and their operational log transport are outside this OpenAPI inventory. The catalog therefore has no standalone Operations Logs, Realtime & Connectivity, or Reporting child tag. Client software export remains in Software Inventory. MCP policy administration and delegated policy operations have separate child tags. The managed application adapter has its own child tag.

## Contract comparison

The [comparison receipt](contract-comparison.json) records identical normalized SHA-256 values for each before/after pair. The comparison removes only introduction and operation copy, navigation metadata, and the ephemeral fixture port, then sorts object keys and retains array order. Paths and methods, operation IDs, request and response metadata, schema definitions, references, content types, security alternatives and security schemes matched. Before and after, the Web proxy served the same document as the API. The captured ApiExplorer method, route template and policy inventories also matched. The document remains OpenAPI 3.1.1 with API contract metadata `1.0.0`.

## Rendered Scalar

| Before | After |
| --- | --- |
| [Flat sidebar and title](before-desktop.png) | [Functional groups and introduction](after-desktop.png) |

Chromium used the installed Scalar package through `/api/docs/`. **Getting Started** opened initially, and the other 12 functional groups started collapsed. The Models section remained available. Keyboard expansion, child-tag expansion, search, the JSON download, and the eight authentication choices were exercised. A read-only Try it request to the version endpoint returned 200 through the Web origin. [Expanded navigation](after-expanded.png) · [Search results](after-search.png)

Search for **Read historical metrics settings** opened the operation under **Monitoring & Telemetry → Historical Metrics**. Scalar's operation anchors include the tag slug. For example, the version route moved from `#tag/healthdiagnostics/GET/api/v1/system/version` to `#tag/version-capabilities/GET/api/v1/system/version`. The operation map supplies the prior and current tags for moved links. Generators that use tags to organize SDKs can generate different class or module names.

## Regression coverage

The existing fast test jobs run the generated-document guard in both environments, the production Web proxy comparison, representative classification and authentication tests, and the missing, duplicate and unknown assignment cases. Local fixture validation exercised runtime authorization boundaries in the existing API and core tests. Production deployment acceptance is tracked by the owner.

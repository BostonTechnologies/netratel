# Client release artifacts

Use `netratel_client_releases` over HTTP or native stdio to administer the instance release catalog. The CLI exposes the same operations under `netratel client-releases`.

The authenticated account or integration credential needs the **instance** `artifact.publish` grant, OAuth scope `netratel.mcp.admin` and an allowing MCP ControlPlane policy. Authorize the release operations explicitly. Deletion and retention apply require a policy that allows destructive confirmation. Requests have no tenant or agent target.

## Release review and import

| Operation | Request data and result |
| --- | --- |
| `list` | Local catalog page. Optional `page`, `pageSize` (20, 50 or 100), `search`, `channel` and `runtimeId`. |
| `get` | Exact `version`. Returns runtime release IDs and revisions, inventory and dependencies. |
| `upstream_releases` | Trusted GitHub discovery. Optional `channel` (`all`, `stable` or `prerelease`), zero-based `page` and `refresh`. |
| `import` | Trusted upstream numeric `releaseId` and exact `version`. Preview and confirm to queue import. |
| `import_status` | `importId`. Returns overall and per-runtime progress and errors. |
| `verify` | `importId`. Rechecks local SHA-256, manifest and imported build commit. The import worker verifies upstream release evidence under the existing source trust configuration. |
| `approve` | `importId`, current `expectedUpdatedAtUtc` and `confirmPrerelease: true` for a prerelease. Approval publishes and enables the verified pack in this instance. |
| `enable`, `disable` | Exact runtime `releaseId` and current `expectedRevision` from `get`. Enabling verifies the archive checksum. |
| `download` | Exact `version` and `runtimeId`. Returns a pinned path, file name, size and SHA-256. Fetch the path on the same API origin with authorized REST credentials and verify the bytes. |

Use `request: { "data": {} }` for default query options. Operations without request data take `request: {}`. Mutations first accept the exact request with `confirm: false` or omitted. Review the result, then repeat the data with `confirm: true` and the returned `request.planToken` and `request.idempotencyKey`. Keep opaque values out of ordinary logs and task summaries. The CLI uses `--body-file` or `--body-json` for data and `--confirm --plan-token … --idempotency-key …` for confirmation. Add `--save-to ./client.zip` to `netratel client-releases download` to save the archive after verifying its size and SHA-256.

## Inventory, deletion and retention

| Operation | Request data and result |
| --- | --- |
| `inventory`, `retention_preview` | Local page options. Reports runtime coverage, candidate versions, blockers, and owned, retained, and eligible bytes. |
| `storage_summary` | Instance totals and count of catalog records that differ from local metadata or archive size. |
| `dependencies`, `preview_delete` | Exact `version`. Reports dependency evidence and an `inventoryToken` for the reviewed files and catalog. |
| `confirm_delete` | Exact `version` and `inventoryToken`. Preview the mutation to get the caller-bound confirmation values, then confirm. |
| `deletion_status` | Recent durable deletion receipts and reclaimed bytes. Use it after a partial or uncertain cleanup. |
| `retention_apply` | A bounded `inventoryTokens` map from exact eligible version to preview token. Preview the mutation, then confirm. |

The journal operates at version granularity. A dependency on one runtime protects the version. The instance keeps the latest two stable and two prerelease archives per runtime by semantic version. Enabled rollout releases, tenant pins, installed and last-known client versions, rollback sources, unexpired grants, live transfers, active imports, and unsettled update attempts also protect their versions. A registered client without usable authenticated version evidence blocks deletion. Client discovery reports version observation time and online, last-known or unknown status. Resolve unsettled dependencies and repeat the preview when the evidence changes.

Configure `ClientArtifactRetention__KeepStablePerRuntime`, `ClientArtifactRetention__KeepPrereleasePerRuntime` and `ClientArtifactRetention__MaximumBatchSize` as instance settings. The batch default is 10 and the maximum is 20. `ClientArtifactRetention__ApplyEnabled` defaults to false. Set it explicitly to true to allow reviewed retention application. Upgrade introduces no deletion schedule. Use **Clients → Release management → Artifact retention** for the equivalent web review. The API reference describes the archive, verification and retention routes.

For owner acceptance, start by comparing `storage_summary` with a paged `inventory`. Discover a trusted release, import and verify it, then approve it and check both the enabled runtime revisions and a downloaded archive hash. Inspect a protected version and confirm its blockers. Review an obsolete disabled version with no dependencies, confirm its deletion from the reviewed inventory, and inspect its receipt. Compare owned bytes before and after and verify that catalog entries and historical update records agree with the receipt. Use the stored receipt as the result of an idempotent replay.

For MCP skills and subagents, keep the operation input exact across preview and confirmation. Treat `last_known` as evidence for protection and `unknown` as unresolved. Report per-version outcomes from a retention batch and reconcile uncertainty through `import_status`, `get` or `deletion_status` before retrying.

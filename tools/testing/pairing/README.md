# Actual source-pair acceptance

`tools/ci/run-pairing-acceptance.sh` runs the current NetRatel and an explicitly selected RatelDesk source checkout through ordinary Debug builds, PostgreSQL migrations, unattended local-administrator bootstrap, and normal production hosting. It requires the .NET SDK pinned in `global.json`, Python 3, Node 20 or newer with npm, OpenSSL, and the Linux Docker socket. The current Debug production Client executes in a disposable .NET 10 runtime container so its real enrollment credentials cannot affect a host installation.

Set absolute source roots and a fresh runtime directory outside either checkout:

```bash
export NETRATEL_PAIRING_SOURCE_ROOT=/path/to/netratel
export RATELDESK_PAIRING_SOURCE_ROOT=/path/to/rateldesk
export NETRATEL_PAIRING_RUNTIME_ROOT=/path/to/disposable/pairing-run
bash "$NETRATEL_PAIRING_SOURCE_ROOT/tools/ci/run-pairing-acceptance.sh"
```

The optional **pairing** workflow is also the clustered release validation gate.
Use the same entry point above on Linux with `certutil` from the Debian
`libnss3-tools` package. It runs the clustered phase before the longer
business scenarios, using a fresh database and private certificate authority.
Two NetRatel API processes share PostgreSQL and keys. The browser and API
clients trust the fixture CA only for this run. The Web and API origins
use separate HTTPS listeners. The loopback ingress selects a replica,
blocks discovery and drops successful exchange replies after peer commit.
It also withholds reverse API response headers until discovery times out
and verifies that the peer reference arrives within the exchange deadline.
The browser reloads, resumes the original operation on the other backend,
saves the specified automation mapping and tests it from both products.
The gate also checks offline mapping deletion, replacement, late cleanup
and acknowledged full deletion. The phase fails on a missing assertion
or cleanup failure. It never modifies a deployed installation.

The helper installs pinned Playwright 1.63.0 and its Chromium. Set `PAIRING_BROWSER_WITH_DEPS=1` on an ordinary hosted runner to install Chromium's operating-system dependencies. Existing proxy and CA settings are inherited. `DOTNET_HOST_PATH`, `DOTNET_CLI_HOME`, `NUGET_PACKAGES`, and `PLAYWRIGHT_BROWSERS_PATH` can select existing tool installations and caches.

The bounded check drives both actual parent account pages at desktop and narrow widths in light and dark themes. It generates and replaces a code, rejects the replaced code inline, pairs from each product, and saves distinct named mappings with the selected capabilities. It checks View and read-only Test, enrolls the actual Client, admits real disk telemetry, creates a controlled threshold and published Flow, loses a success response after the receiver's durable incident/receipt commit, and verifies the sender recovers the original receipt and identical replay remains one incident. It binds and runs a legacy fixed-agent job, then creates ordinary explicit-node and HA jobs through the saved RatelDesk connection, independently reads their executable definitions from NetRatel, and runs one native worker for each modern parent. It observes real native acknowledgement, bounded shell execution, authenticated final callbacks and harmless callback replay for all three paths.

Four additional rendered form journeys cover an initially unlinked ordinary local requester, controlled administrator failure, a distinct on-behalf requester, and a lost terminal callback with unavailable receipt reads and a RatelDesk restart. Each retains the original organization, saved binding, exact request/task/provider attempt, one admission and duplicate-safe submission receipt. Healthy task/header/workflow updates must render within two seconds of the real PostgreSQL journal transaction commit through the actual gateway SSE path. The lost-callback case must first reach durable outcome-unknown reconciliation with its manual dependent blocked and recovery available, then accept the original late result without retry/admission and unblock that dependent. Parent outcomes must be Completed for the two successful single-task forms, Failed for the explicit FailRequest case, and InProgress for the recovered case with a pending manual task. Native command markers and exit codes prove each selected worker's actual result.

Restart/deletion checks retain thirteen run rows (one legacy plus six parent/child pairs), eight request tasks, the original receiver incident/receipt and exactly one correlated confirmed-failure incident. Finally, the check deletes each local connection from its rendered page while the peer is stopped, repeats deletion, restarts, and verifies local authority remains removed while business histories remain. The same captured business bearer must be accepted immediately before deletion and denied while still unexpired afterward. The disposable fixture uses the supported 900-second access-token lifetime to allow bounded native work and restarts to finish before that revocation check.

A passed `acceptance-receipt.json` is written only after every required stage and owned resource cleanup succeed. It records both source SHAs, dirty status, captured and current working-tree hashes, and the actual Client/runtime assembly hashes. Safe source-manifest evidence records dirty file names. Set `PAIRING_REQUIRE_CLEAN_SOURCE=1` for the final commit-bound run; this rejects dirty or changed source trees. The remaining `evidence/` directory contains masked screenshots and safe assertion summaries; `NETRATEL_PAIRING_EVIDENCE_DIRECTORY` can select an artifact directory for those safe files. Codes, passwords, enrollment credentials, bearer tokens, signing keys, database credentials, raw captured requests, and private native logs are not retained. A failing command exits nonzero and does not produce a passed receipt.

This check uses genuine existing-disk telemetry. It does not claim the separate privileged loop-device/ext4 allocation proof ran. The reusable allocation helpers remain independent of the pairing lane.

Set `PAIRING_AUTOMATION_TRACEABILITY=1` (the optional workflow’s `pairing_traceability` input) to extend this same fixture with an explicitly approved dual-purpose mapping and immutable internal template. The extra native one-target directory job succeeds through five activities, fails at activity six with exit code 2, and creates one v2 incident/report/source relation. This additional task uses the existing `Continue` failure policy so the separate RatelDesk confirmed-failure escalation does not create another incident; the original native execution and task must still report failure. The earlier `FailRequest` journey continues to prove that policy’s failed parent and built-in escalation. Its committed acceptance response is lost and recovered without duplicate effects while the terminal callback is held. Both external references must locate the native request, aggregate run and flow. Actual report, related-resource and template-preview surfaces are captured at desktop/narrow widths, light/dark/custom palettes, native 200% browser zoom and keyboard focus. The shared five-target synthetic preview remains distinct from the one real native target. The extended cleanup checks retain exactly three incidents, two receiver receipts, fifteen run rows and nine tasks. Native zoom uses the existing companion browser extension and must run on a runner where extensions are permitted.

The display matrix reuses loaded authenticated views within its normal and native-zoom browser contexts. It starts one issuer rate-limit window after the HTTP journey, then loads the catalogue and keyboard-activates the synthetic preview once per context. Production issuer and login limits remain enforced; appearance changes do not repeatedly mint credentials or repeat native work.

With traceability enabled and authored reports disabled, the real disk incident uses revision 2 of the infrastructure monitoring template. The fixture compares the typed context in the prepared action, receiver request and retained staff report. It verifies that the preview matches the committed title, description and first message, and that the authorized staff report contains all three source links.

The hosted lane stages the companion in the runner's temporary directory and requires unchanged clean source trees. The companion checkout is therefore recorded independently rather than appearing as an untracked directory inside the NetRatel source tree.

The opt-in `PairingLifecycleTests` wrapper runs the same entry point when `NETRATEL_PAIRING_ACCEPTANCE=1` and verifies the safe receipt. It requires both source roots explicitly; there is no released-image fallback or mandatory companion fetch in regular unit tests.

For the focused Final Save correction, `tools/ci/run-pairing-save-acceptance.sh` accepts the same explicit corrected source roots and a fresh runtime root, plus `NETRATEL_PAIRING_BASELINE_SOURCE_ROOT` pointing to a clean isolated checkout of the released NetRatel source. It builds only the baseline API and the corrected API/Web/migration graph. Its owned, certificate-validated RatelDesk front door uses default HTTPS port 443 with matching identity/storage API settings. Port 443 must be available.

This optional check uses one desktop viewport. It generates once in NetRatel, consumes in RatelDesk, selects real tenants/customer/name and both capabilities, and records the baseline receiver guard failure. It replaces only NetRatel's API with the corrected Debug runtime while retaining the pair, database, keyrings and RatelDesk form, then retries that draft once. A second disposable fixture proves the corrected fresh journey completes on its first Save. It creates no native execution or incident; business counts must remain zero. Each journey's `save-acceptance-receipt.json` is written only after positive cleanup, with source identities, runtime hashes and separate Save attempt counts. This is controlled source acceptance; deployed configuration and owner acceptance remain separate evidence.

### Authored disk incident

Set `PAIRING_AUTHORED_REPORTS=1` or use the optional `pairing_authored` workflow input with a v4 receiver. The disposable mapping explicitly grants report creation. The fixture saves, reopens, previews and publishes a monitoring report, uses its immutable reference in a Flow, and verifies the real disk occurrence, customer message, staff report, source relation, default queue, lost response and identical replay. The default path retains the previous contract. Combine with `pairing_traceability` to run the independent execution-failure journey as well. The authored case publishes both source pins in one unified Flow. It serves synthetic HTTP responses on a private interface, grants only that endpoint, then requires three scheduled failures, one recovery and a new breach. The scheduled sensor must add exactly two incidents and two receipts. The combined traceability and authored run ends with five incidents, four receipts, fifteen job runs and nine tasks. This test does not exercise a failed-over replica.

### Named queue delivery

Choose `pairing_queues` on the optional integration workflow, or set both `PAIRING_AUTOMATION_TRACEABILITY=1` and `PAIRING_NAMED_QUEUES=1` locally. Use a RatelDesk source revision with v3 queue routing. The isolated pair creates two groups, approves both on the saved mapping, refreshes the original connector and selects one group by name. A native Job emits coloured stderr and exits with code 2. The check verifies the classified excerpt, the selected queue on the committed ticket and receipt, and exact replay after a lost response. The default traceability path continues to verify v2.

### Scheduled failures in a named queue

Choose `pairing_sensor_queue` with a v4 receiver. For a local disposable pair, set `PAIRING_AUTHORED_REPORTS=1` and `PAIRING_SENSOR_QUEUE=1`. The two branches of one published Flow use the same connector and route a disk incident and scheduled HTTP failures to two different newly approved groups. The receiver ticket and committed receipt must both name the chosen group. Use authored reports without the queue option for Main Queue coverage. The fixture drops the first Sensor create response after the receiver commits. It requires a matching receipt without a second create request, then observes 50 more failed polls with the same occurrence and no extra delivery. A healthy reading clears the alert. The next outage must produce a new incident and receipt. These polls add about 14 minutes at the real 15-second interval. Assignment mail is disabled in this fixture.

# NetRatel repository instructions

Read this file at the start of every task in this repository, especially before changing release code, CI, tags, or GitHub releases.

## .NET skills

Prefer retrieval-led reasoning for .NET work: skim repository patterns, consult the relevant installed skill, implement the smallest change, and note any conflicts. Repository policies below take precedence over generic examples, particularly CI cost, release authority and test selection.

The repo-local [dotnet-skills installation](docs/integrations/dotnet-skills.md) is in `.agents/skills/`; open the matching `SKILL.md` and its referenced files as needed. Directory names match skill IDs.

- C# / concurrency / API compatibility: `modern-csharp-coding-standards`, `csharp-concurrency-patterns`, `csharp-nullable-reference-types`, `api-design`, `type-design-performance`.
- Akka.NET: `akka-net-best-practices`, `akka-net-testing-patterns`, `akka-hosting-actor-patterns`, `akka-net-aspire-configuration`, `akka-net-management`.
- ASP.NET Core / Aspire: `aspire-configuration`, `aspire-service-defaults`, `aspire-integration-testing`.
- Data / configuration: `efcore-patterns`, `database-performance`, `dependency-injection-patterns`, `microsoft-extensions-configuration`.
- Testing: `cscheck`, `testcontainers-integration-tests`, `playwright-blazor-testing`, `snapshot-testing`.
- Build / dependencies: `dotnet-project-structure`, `dotnet-local-tools`, `package-management`, `serialization`, `sdk-container-publishing`, `aot-trimming`, `opentelemetry-net-instrumentation`.
- Quality: consult `dotnet-slopwatch` after substantial generated/refactored code and `crap-analysis` when changing tests for complex code. Use focused checks; do not add mandatory deep acceptance or new CI infrastructure merely to follow a generic example.

Run `python3 tools/ci/run-slopwatch.py` with Slopwatch 0.5.0 for authored or
refactored source and MSBuild changes before handoff. The same full-tree Info
gate runs in PR and release validation. Document baseline and policy changes in
the PR. See the [tooling guide](docs/integrations/dotnet-skills.md).

The upstream specialist agents are assistant-specific and are not installed as part of this Codex skill copy.

## Interactive filesystem authorization

Interactive human filesystem access is governed by effective RBAC and authorized tenant/client targeting. MCP and noninteractive filesystem path restrictions must not be imposed on interactive human users. Introducing an additional interactive filesystem authorization prerequisite requires explicit owner approval.

## Flow Editor configuration

- Keep node settings sidebars to compact summaries and simple fields. Use responsive, searchable, fullscreen-compatible management dialogs for large catalogues, multi-select sets and repeated complex forms. Stage changes locally with explicit Apply and Cancel.

## Product version

- `Directory.Build.props` is the only file to edit to change the product version. Derive release tags, archive names, container tags, and the distributed manifest from its evaluated version.
- Do not add a second committed product version or a version-specific release workflow, CI job, test name, artifact-set name, or container package repository. Keep build and validation identities generic across releases.
- Do not pin the previous release version or image digests in CI. Select the latest completed published release and use its publication record for upgrade tests.
- Historical release notes may identify the release they describe; they must not control the build or publication version.

## Build and release pipeline

- Own a requested release through tagged validation, hosted publication, and public distribution verification. Monitor the runs through completion and recover in-scope failures before handoff.
- Run release builds and container publication on GitHub-hosted Actions. Do not build release containers or run release builds on the operator's local machine.
- The tag-triggered build must validate all required targets. Publishing a GitHub release must trigger the generic publication workflow; an already-published release must be dispatchable by tag.
- Before any registry write, match the tag, `Directory.Build.props` version, public commit, successful release-build run, and authenticated artifact receipt. Never overwrite an existing release image tag or a release asset with different bytes.
- Publish all required downloadable archives, checksums, SBOMs, the digest-pinned Compose bundle, and the publication record. Publish the five images in the fixed public package repositories: `netratel-api`, `netratel-web`, `netratel-migrations`, `netratel-mcp-http`, and `netratel-client`.
- Distribution integrity is complete only after public asset checksums, immutable image digests, scans and anonymous image pulls pass. Functional acceptance may remain pending owner testing; publication metadata must distinguish these states and must not claim unexecuted smoke passed. Report the GitHub Actions run URL so the owner can watch progress.

### Autonomous recovery for an explicitly requested public release

- Own the release through required PR and main checks, the exact-tag build, hosted publication and independent verification of the actual public artifacts. Before allocation, recheck current `main`, remote tags, published releases, drafts, publication journals and in-flight workflows. Coordinate with other releases and allocate the next unused version only in `Directory.Build.props`.
- Record the requested issues and their implementing PRs before allocating a version. Verify each claimed implementation is an ancestor of the exact release tag, or document a verified equivalent after a squash. Inspect the required tagged implementation and feature-specific checks. List any scope gaps explicitly before release and keep another campaign's release separate. A version bump, open PR, design or disabled placeholder cannot establish feature delivery.
- On failure, inspect the exact workflow, job and logs. Record the cause and classify it as infrastructure, partial distribution or a reproducible source, configuration, packaging, CI or release defect. Repair in-scope defects with focused regression coverage where needed. Submit a normal reviewed PR, merge it after required checks, verify the merged source on `main`, and run the applicable hosted release process again.
- Resume the same immutable release when authenticated receipts and the publication journal establish that the exact tag, source, asset bytes and image digests can be recovered. When a consumed version needs corrected source or different artifacts, preserve the failed candidate and its evidence, allocate the next unused beta, and validate and publish the new candidate. A pre-tag failure can be fixed before consuming the proposed version. Preserve all published tags, image digests and asset bytes.
- Allow up to five recovery attempts after the initial failure. For each, record the attempt number, diagnosed cause, corrective action, PR, version and workflow result. Retry a transient failure only when evidence supports the classification. Correct deterministic failures before rerunning them. Preserve required tests, review, security checks, authentication, provenance and integrity controls throughout.
- Escalate earlier when access, credentials, signing approval, a conflicting release, an external dependency or a safety constraint blocks recovery. After five unsuccessful recovery attempts, preserve the evidence and hand it to the owner for escalation to a higher-capability model such as Astra or Pro when available. Include exact run links, the last verified state and the remaining blocker.
- Verify the authenticated publication record against the tag, source and version. Independently download the complete expected public inventory and verify archive checksums, SBOMs, build attestations, provenance and the digest-pinned Compose bundle. Verify all five published GHCR digests through anonymous pulls and require the distribution security checks to pass. Report the public URLs, immutable digests, workflow results and functional acceptance evidence. Public beta publication leaves production rollout and GA approval with the owner.

## Fast CI and owner functional acceptance

- Required PR and main validation must finish successfully in under 20 minutes on standard GitHub-hosted runners; target 10–15 minutes. A timeout, cancellation, skipped required execution, or zero-test result is not a pass.
- Keep restore/build, fast regression tests, and functional smoke visibly separate. Report meaningful stage durations and the selected test groups.
- Default CI covers compilation, source/artifact integrity, fast component/unit tests, and focused API/PostgreSQL regressions. Prefer the smallest deterministic test at the layer owning a behavior.
- Full product-pair startup, native client install/update/execution, real-time rotation/recovery/soak, browser acceptance, and deployment/upgrade matrices are opt-in manual checks. Give expensive tests explicit categories so they cannot silently enter generic test commands.
- Do not add mandatory deep acceptance for every new feature or duplicate an existing scenario across multiple layers/platforms without a concrete need and an explicit owner request for the additional automatic cost.
- Existing targeted tests and relevant execution evidence are sufficient for a focused change. Do not add implementation-mirroring tests, exhaustive speculative cases, unnecessary wait loops, broad rerun requirements, or new evidence frameworks just to expand a pass count.
- Keep real assertions and failure propagation. Do not use continue-on-error, fake receipts, zero-test selectors, retries until green, suppressed assertions, or shorter timeouts to manufacture a successful duration.
- Owner deployment testing with OTEL/log inspection is the intended functional acceptance path. A distributed artifact may be build/integrity verified while manual functional acceptance remains pending; label those states accurately.
- Preserve production auth/tenant/credential/rate-limit behavior and release version/source/checksum/digest/immutability checks. Reduce test cadence and duplicate work rather than weakening the product.
- For a change that adds CI work, inspect its measured incremental cost and retain the workflow budget. If an expensive diagnostic is useful, place it in the optional workflow by default.

## Review discipline

- Do not rename or clone generic CI tests and jobs for a release candidate. Extend the existing generic checks when coverage changes.
- For a version bump, verify that changing only `Directory.Build.props` updates every generated version output. Keep release notes and historical evidence separate from configuration.
- Preserve partial-publication evidence and journals for recovery. Do not claim release completion from a passed rehearsal, a tag, or a published release page alone.

## GitHub issues and release notes

- Read the issue's acceptance criteria and latest evidence before starting work or changing its status. Reference the issue in the implementation PR and link the merged commit and relevant validation runs in the issue update.
- Close issues as completed once their acceptance criteria are verified. Use `Fixes #123` when the merged change fulfills the issue. Use `Refs #123` for partial fixes, pending deployment checks, or external dependencies, and record the specific remaining work in the open issue.
- Keep source, hosted test, distribution, and live acceptance evidence distinct in issue updates. Preserve earlier failure evidence and use synthetic data in public examples.
- Write concise GitHub release notes for stable releases and betas. Summarize user-visible changes and upgrade steps, link the corresponding issues, and state any limitations that affect testing. Report the hosted build and publication links and keep functional acceptance pending until it has been exercised.

## Documentation placement and integrity

- Before creating documentation, inspect `docs/README.md` and the existing category tree. Update the existing canonical guide first; otherwise put the new document inside the closest existing category.
- Do not add ad hoc reports, plans, release notes, troubleshooting notes or setup guides directly to `docs/` or the repository root. A new category needs a clear durable purpose and an entry in `docs/README.md`.
- HTTP MCP documentation belongs under `docs/mcp-http/`; deployment instructions belong under `docs/deployment/`. CLI/stdio and shared tooling configuration belong under `docs/integrations/`.
- The only docs-root files are `README.md` and the distribution-required legal notice `THIRD-PARTY-NOTICES.txt`. Do not create redirect stubs for moved documents. Record old-to-new destinations in `docs/implementation/documentation-move-map.md`.
- Move documents with all inbound/outbound links, generated/distribution references and assets updated. Preserve legal notices, published assets/tags, useful content and historical evidence; check path case on Linux.
- Keep current instructions distinct from historical evidence and implementation plans. Never include real credentials, private deployment values or unredacted logs in examples.
- Operator setup guides must show runnable entry commands, the terminal where each runs, and how to obtain every referenced local tool. Keep host/server setup distinct from client setup in the command reference.
- Use synthetic domains, paths and identities in public guides, screenshots, PRs and release notes. Never copy private operator deployment-manager names, topology or handoff transcripts into public documentation. Preserve compatibility identifiers in code where needed.
- Run `tools/ci/validate-layout.sh` for documentation placement/local-link validation. Keep this check lightweight and part of existing fast CI; do not add an external-link crawler or mandatory deployment acceptance.

## API documentation taxonomy and integrity

- Maintain the Web-hosted Scalar reference as a curated, hierarchical product API. `NetRatelOpenApiCatalog` owns the ordered functional groups, canonical tags, descriptions and operation classification.
- Assign every new or modified documented REST operation exactly one canonical tag in an existing functional group. Add a concise action-oriented summary and an accurate description. Document applicable authentication, permissions, tenant scope, parameters, pagination and responses. Reuse established product terminology and avoid ad hoc tags, slash-combined names, flat top-level entries and catch-all categories.
- Add a functional group only for a distinct product domain. Explain taxonomy changes in the PR and update the catalog, endpoint mapping, generated-document tests and canonical guidance together.
- Preserve operation IDs, HTTP contracts, authentication and endpoint visibility. Keep authorization, tenant isolation, CSRF and proxy rules in force. Use synthetic or redacted examples and screenshots.
- Run the focused generated OpenAPI tests before submitting an API-affecting PR. Each documented method and template needs one canonical tag, a unique ID, resolvable references and deterministic, populated navigation. Verify rendered Scalar navigation when changing the taxonomy or UI. Extend the current fast suite and resolve failures before merging.

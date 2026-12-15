# Immutable alert reports and the RatelDesk v4 receiver

Status **Candidate** for [#1140](https://github.com/BostonTechnologies/netratel/issues/1140) and [RatelDesk #553](https://github.com/BostonTechnologies/rateldesk/issues/553).

## Decision

Store one versioned definition per report draft, with separate subject, primary and staff fragments. Keep the original restricted HTML as the source for both visual edits and code. Use the existing Blazor application, its Flow dialogs and editor, and the platform XML reader. This keeps the authoring model inspectable and adds no rich editor dependency, remotely fetched scripts or new license.

Use the existing Flow tenant transaction lock to serialize publication against report retirement. Saving compares a concurrency version. Publishing records the editor, a new revision number, the exact definition and content and layout digests. An action's presentation reference uses mode `netratel`, template ID `sensor:<guid>` or `monitoring:<guid>`, a decimal revision, the v2 context schema and both SHA-256 digests. The branch can check the source before any network request. The server resolves by tenant and verifies the complete pin. A retired report remains available to actions already published. No version pointer is followed during retry.

## Data boundaries

| Field family | Authoritative input | Exposure |
| --- | --- | --- |
| Source, label, trigger, state, severity | Typed alert event and occurrence projection | Escaped customer-safe fields, subject to text validation |
| Sensor outcome, status, count, timing, measurements | Admitted sensor evidence and pinned rule | Customer fields use protocol and status, with no endpoint, payload, header, secret or resolver |
| Expected status or threshold | Sensor configuration at admission | Numeric range or typed threshold only |
| Recent readings | Current observation plus up to nine older completed polls from the same tenant, sensor and revision | Bounded rows. A first failure needs the complete recorded breach streak. A missing success stays unavailable |
| Infrastructure, disk and service metrics | Frozen monitoring snapshot and admitted disk facts | Only the typed projection. Retained resource details use audience checks |
| Occurrence links | Authorized source context and configured public origin | Receiver validates and appends to staff content only |

The field catalogue declares the audience for each path. No arbitrary output, script, free-form AI transcript, remote image, author-supplied URL, reflection or expression evaluation is supported. Preview uses synthetic inputs. Source authorization, queue, connector readiness and delivery admission remain independent of the permission to edit a report.

## Delivery and rollback

The receiver must be upgraded and the dedicated System Connection grant reviewed before enabling this mode. The producer checks the peer, the grant, source scope, supported contract and preview. It freezes the normalized v4 request with the existing key and receipt workflow. The receiver validates HTML and derives a separate customer message and staff record. A lost response uses receipt reconciliation. A capability or permission error must stop delivery without creating a second incident in another format.

The additive PostgreSQL migration creates `IncidentReports` and `IncidentReportRevisions`. Roll back by stopping new custom publications, returning future routes to a separately reviewed compatible version, draining or reconciling v4 work and preserving the database and original receiver. Reverting the migration drops report history. Back up first and keep historical v4 receipt readers available.

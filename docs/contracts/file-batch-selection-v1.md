# File batch selection v1

Issue #348 defines a Files-page selection surface without treating browser row IDs as authority.

## Selection modes

- **This page:** local checkboxes, including Shift-click range selection, select only rows rendered on the current page.
- **All search results:** `POST /api/files/selection-snapshots` accepts the active Workspace and normalized File search/facets. The server re-evaluates the authorized result set and stores only opaque FileObject identities.
- A snapshot is bound to its actor, Tenant, Workspace, normalized query/facets, expires after five minutes, and is capped at 100 identities. `Overflow` returns no snapshot and requires the user to refine the search.
- A local selection or a new/cleared/changed search clears the browser's snapshot reference. Snapshot IDs are opaque handles, never mutation authority.

## Batch actions

<!-- coderabbit-ai-generated:v1 -->

<!-- coderabbit-ai-generated-section:v1:e48b29f0d2130e56c5d10bcd6cbd6f1d079b9da404cab044325866d37c9584af -->

`POST /api/files/selection-snapshots/{selectionSnapshotId}/delete` consumes a snapshot once and rechecks current File inventory visibility. It reuses the existing single-file delete command for each still-visible identity; the command reloads and reauthorizes the FileObject. An unavailable selection gets a generic failure without a FileObject ID and is skipped by the delete command. Counts still account for the full selection, and deletion is best-effort and non-atomic.

<!-- /coderabbit-ai-generated:v1 -->

Deletion remains a soft delete. The dialog states the exact count and that recovery follows the organization's policy. It must not promise a browser restore action.

Move and Share are intentionally disabled until their server command contracts are available. Download remains the existing single-file grant flow; there is no client-side multi-file download loop.

## Security and privacy requirements

- Capture requires the current actor to view the Workspace file inventory.
- Capture and execution use current Tenant filters and reauthorization; a snapshot never bypasses a revoked permission.
- Per-item failure details do not reveal whether an inaccessible resource exists.
- The client stores only an ephemeral snapshot ID/count/expiry in memory and clears it across authorization, session, Workspace, and search boundaries.

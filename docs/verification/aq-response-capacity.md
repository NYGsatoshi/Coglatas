# AQ response capacity

Campaigns and targets each have an optional response limit. A new acceptance must fit both configured limits. A null limit is uncapped, and a zero limit closes reception to new intents. The management response reports whether each scope has exact acceptance history. Changing the limit requires the existing management capability and expected record version.

The public submission transaction validates the code authority and locks the campaign before the target. A valid 24-hour replay returns the original receipt before the new-intent capacity check. The database accounts for the canonical insert in the same transaction as the submission, required audit and invalidation. The accounting marker on each new survey acceptance is immutable. Void and erasure leave the accepted count intact. Reducing a cap also preserves that count.

Operators can stop and resume reception for a target independently of its results. Public form and submission responses distinguish manual stops, deactivation, the reception window and exhausted capacity. Existing clients can continue to use the `open` and `closed` states and `InvalidStateTransition` error code.

The Web manager displays reception timestamps in the Event time zone and falls back to UTC if the browser cannot format that zone. Window edits accept UTC or an explicit offset for the Event time zone. An ambiguous daylight-saving overlap can use either valid offset. A nonexistent wall time is rejected. Empty target boundaries inherit the corresponding Event boundaries. The server applies its existing window intersection and scope validation.

An optional target setting enables a review of the selected answers in the Web interface. The review checks the current publication and reception before creating an idempotent submission attempt. Review and reconnect checks use memory only. Confirmation neither reserves capacity nor changes the submission request shape.

## Upgrading existing scopes

The schema adds nullable limits and empty counters. The migration leaves existing campaign and target history unresolved, with uncapped admission through the capacity-aware application. Counters on unresolved scopes initially cover acceptances committed after the writer fence. New scopes created by the capacity-aware application have an exact initial count of zero.

Complete both capacity migrations before starting the new application writer. Older server builds omit the accounting marker, so the database rejects their new survey inserts after cutover. Ordinary Forms continue using their existing submission path. The fence installation stops if it finds live state written by the interim development implementation. Review that database separately before installing the fence. A rollback that resumes an older writer requires reconciliation before exact capacity operation resumes.

## Historical reconciliation

An authorized database operator may invoke `aq_maintenance.aq_reconcile_response_capacity` after independently verifying that the tenant's pre-cutover acceptance evidence is complete. Record the approved evidence reference and any permissible historical erasure mappings before running the operation. Only the database maintenance path can reconcile a cumulative count. The maintenance schema uses PostgreSQL's default owner access. The function checks that the effective role owns `survey_campaigns` before reading or changing capacity. A logical restore preserves these controls.

Pass the tenant ID, the opaque UUID of the reviewed evidence, and a JSON object mapping an erased legacy acceptance audit row ID to its proven target ID. Leave the map empty when all accepted rows remain. The function checks a one-to-one association between legacy acceptance audits and current canonical rows or reviewed mappings. It counts voided acceptances. Existing post-cutover counters cover later erasures. The function returns `unresolved` if a historical acceptance cannot be associated with a target, evidence duplicates an acceptance, a retained acceptance is missing an audit, or an erased mapping does not belong to the tenant and matching legacy audit. The tenant's unresolved caps remain unavailable while its history is incomplete.

The function locks the tenant's existing campaigns before their targets. It adds each legacy contribution to the applicable post-cutover counts and writes one summary audit in the same transaction. The summary includes the reviewed reference, a digest of the accepted audit registrations and their target mappings, and counts. A rerun against reconciled scopes returns `alreadyReconciled` and preserves the prior result.

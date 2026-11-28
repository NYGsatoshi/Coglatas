# AQ response capacity

Campaigns and targets each have an optional response limit. A new acceptance must fit both configured limits. A null limit is uncapped, and a zero limit closes reception to new intents. The management response reports whether each scope has exact acceptance history. Changing the limit requires the existing management capability and expected record version.

The public submission transaction locks the campaign before the target and validates the current public code, publication and parent eligibility. A valid 24-hour replay returns the original receipt before the new-intent capacity check. Each newly committed acceptance advances both counters in the same transaction as the submission, required audit and invalidation. Void and erasure do not restore capacity. Reducing a cap leaves the accepted count unchanged.

## Upgrading existing scopes

The schema adds nullable limits and empty counters. The migration leaves existing campaign and target history unresolved, so their existing uncapped reception continues. Their new counters record acceptances handled by the capacity-aware application and do not represent historical totals. New scopes created by the capacity-aware application have an exact initial count of zero.

An upgrade must prevent old application instances from accepting responses for a scope that the capacity-aware application treats as exact. Fence old acceptance writers before enabling cap changes or creating new scopes with exact history. A rollback that resumes an old writer similarly cannot preserve enforceable capacity and requires a separate reconciliation before exact operation resumes.

The authoritative cumulative count for a legacy scope requires uniquely reconcilable historical accepted submissions, including later voids and permissible evidence of any erasures. The audited historical backfill is a separate qualification item. Keep the cap unavailable wherever the pre-cutover population cannot be established. Do not use the surviving result count as a substitute.

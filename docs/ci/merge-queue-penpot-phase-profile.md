# MQ-05 bounded Penpot phase profiling

Refs #2450, #2445 and #2511. This draft is stacked on the qualified
reference head `cad23fb7d761fda4cc8e4b28e5ef8ab01d60cf75`. Do not merge or
retarget until the parent and this candidate satisfy their separate review and
integration conditions. No optimization or protected gate adoption is claimed.

The matched-source reference pair on run 46874193900 showed the same 474
identities, 461 successes and 13 existing skips; the browser execution varied
from 925.630 to 1043.319 seconds without source or build changes. The native
list reporter places the eight Penpot viewport cases at 90.6 and 101.7
seconds in total. These rounded times do not identify the limiting operation.

The existing Penpot test now uses bounded monotonic phase timing when the
already existing frontend execution observation flag is enabled. It retains
all assertions, navigation, two themes, four viewport sizes, actual axe calls,
screenshots, attachment names and payloads, test timeout and selection. No
workflow, worker, retry, test manifest or required-check change.

A completed successful case emits a single `MQ05_PENPOT_PHASE_PROFILE` JSON
line in the existing job log. It contains only source SHA, run ID/attempt,
job key, the two known project names, viewport size, retry index and six
fixed duration/count aggregates. Expected counts for each case:

| Phase | Calls |
| --- | ---: |
| Navigation | 17 |
| Accessibility | 6 |
| Font readiness | 26 |
| Layout verification | 26 |
| Screenshot | 26 |
| Attachments (PNG and layout together) | 26 |

The operation calls are sequential. Total duration covers the instrumented
test body; the residual includes uninstrumented interactions, setup and
assertions. Values are milliseconds rounded to three decimals, not CPU
time. If the scope, clock, count or execution is incomplete, do not emit a
complete profile. An otherwise successful case with unavailable evidence
prints a fixed incomplete marker; original operation failures still fail the
test and are never converted into success. The disabled path does not read
the clock or emit a record. No test title, browser state, screenshot bytes,
URL, error message or arbitrary context is added to the profile.

Read the actual complete job log and reconcile eight distinct project /
viewport pairs at the tested source, run and attempt, including retries and
the independently validated original frontend observation. Reject missing,
duplicate, incomplete or adverse observations for comparative profiling.
This is a diagnostic observation, not a required-check receipt or a
replacement for existing browser evidence. Compare matched instrumented
reference repeats before selecting an optimization; do not infer that
screenshots, focus checks or accessibility assertions may be omitted.

Run the existing frontend execution evidence Node suite for the three new
controls covering counts, output privacy, incomplete observations, failure
propagation and disabled behavior. Hosted validation is pending. Revert
the scoped profile changes as a unit to remove measurement overhead.

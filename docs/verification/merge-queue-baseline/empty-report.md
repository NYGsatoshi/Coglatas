# Merge queue measurement

Repository `example/merge-queue`, branch `main`.

UTC window `[2026-12-01T04:00:00Z, 2026-12-01T05:00:00Z)`.

Collector revision `fixture-v1`. Capture time `2026-12-01T05:01:00Z`.

Analysis revision `sha256:68b2a7e4c6253a42d45922a97d98dbacd958ba7e11ea018fe78774c6c67ebc31`.

## Coverage

Requested API collection is complete. Observation coverage is complete. The sample is provisional.
captured run-creation cohort; earlier-created runs/reruns may be outside collection
Synthetic fixture contains all execution intervals.

Scan begins at `2026-12-01T04:00:00Z`. Earlier groups retained for joins 0.

## Measurements

| Measure | Value |
| --- | --- |
| Candidate groups created in window | 0 |
| Groups with all required successes | 0 |
| Groups observed green at least once | 0 |
| Groups without an associated queue episode | 0 |
| Attributable landed PRs | 0 |
| Landed PRs per observed hour | 0.0 |
| Unique candidate SHAs / additional attempts | 0 / 0 |
| Known runner execution minutes | 0.0 |
| Runner execution minutes per landed PR | Unavailable |
| Cancelled / rerun execution minutes | 0.0 / 0.0 |
| Incomplete / missing-start jobs | 0 / 0 |
| Incomplete-job lower-bound minutes, additional to known total | 0.0 |
| Unknown PR-base minutes, excluded from known total | 0.0 |
| Boundary-clipped jobs | 0 |

| Duration in seconds | Samples | Excluded | p50 | p95 |
| --- | --- | --- | --- | --- |
| time_to_green_seconds | 0 | 0 | Unavailable | Unavailable |
| queue_wait_seconds | 0 | 0 | Unavailable | Unavailable |
| time_to_land_seconds | 0 | 0 | Unavailable | Unavailable |

Percentiles use nearest rank. Time to green ends at the first instant all registered checks are successful, using first workflow creation as the checks-request proxy.
Group state reflects effective evidence at the window end, including later reruns.
Throughput divides distinct attributable landings by the full window hours. Queue-depth/backlogged throughput is unavailable.
Execution minutes sum each actual completed job ID once after clipping its interval to the window. These values describe observed execution time.

## Runner phases

| Event | Jobs | Execution minutes |
| --- | --- | --- |

| Event | Runner labels | Jobs | Execution minutes |
| --- | --- | --- | --- |

## Candidate groups

| SHA | State | Seconds to green | Latest required check |
| --- | --- | --- | --- |

## Queue episodes

| PR / episode | State | Candidate SHAs | Landed SHA | Queue wait seconds | Time to land seconds |
| --- | --- | --- | --- | --- | --- |

## Profiling leads

run start to job start includes dependency and scheduler delay.
Route mix and cache state remain unavailable. The JSON report lists observed group jobs and declared gate prerequisites.

| Job / step | Window execution seconds | Evidence |
| --- | --- | --- |

## Latest required-check prerequisites

Delay after prerequisites includes orchestration and scheduling. Missing or dynamic runtime names remain unavailable.

| Candidate | Gate | Workflow job | Observed conclusion | Seconds after prerequisites | Evidence |
| --- | --- | --- | --- | --- | --- |

The largest observed steps are profiling leads. Compare matched routes, runner classes and cache conditions before selecting a change.

## Collection diagnostics

No collection diagnostics were reported for the requested API scope.

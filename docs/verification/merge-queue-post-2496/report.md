# Merge queue measurement

Repository `Coglatate/Coglatas`, branch `main`.

UTC window `[2026-12-01T05:46:37Z, 2026-12-01T06:46:37Z)`.

Collector revision `sha256:68b2a7e4c6253a42d45922a97d98dbacd958ba7e11ea018fe78774c6c67ebc31`. Capture time `2026-12-01T08:08:46.507853Z`.

Analysis revision `sha256:68b2a7e4c6253a42d45922a97d98dbacd958ba7e11ea018fe78774c6c67ebc31`.

## Coverage

Requested API collection is complete. Observation coverage is complete. The sample is provisional.
captured run-creation cohort; earlier-created runs/reruns may be outside collection
Capture covers runs originally created in [scan_from, window.to). Earlier-created runs and their later reruns may be absent. Job execution is clipped to the reporting window. Sampled rules describe collection time.

Scan begins at `2026-12-01T05:46:37Z`. Earlier groups retained for joins 0.

## Measurements

| Measure | Value |
| --- | --- |
| Candidate groups created in window | 1 |
| Groups with all required successes | 1 |
| Groups observed green at least once | 1 |
| Groups without an associated queue episode | 0 |
| Attributable landed PRs | 1 |
| Landed PRs per observed hour | 1.0 |
| Unique candidate SHAs / additional attempts | 1 / 0 |
| Known runner execution minutes | 628.85 |
| Runner execution minutes per landed PR | 628.85 |
| Cancelled / rerun execution minutes | 23.066667 / 0.0 |
| Incomplete / missing-start jobs | 0 / 0 |
| Incomplete-job lower-bound minutes, additional to known total | 0.0 |
| Unknown PR-base minutes, excluded from known total | 0.0 |
| Boundary-clipped jobs | 4 |

| Duration in seconds | Samples | Excluded | p50 | p95 |
| --- | --- | --- | --- | --- |
| time_to_green_seconds | 1 | 0 | 1561.0 | 1561.0 |
| queue_wait_seconds | 1 | 1 | 19.0 | 19.0 |
| time_to_land_seconds | 1 | 1 | 1588.0 | 1588.0 |

Percentiles use nearest rank. Time to green ends at the first instant all registered checks are successful, using first workflow creation as the checks-request proxy.
Group state reflects effective evidence at the window end, including later reruns.
Throughput divides distinct attributable landings by the full window hours. Queue-depth/backlogged throughput is unavailable.
Execution minutes sum each actual completed job ID once after clipping its interval to the window. These values describe observed execution time.

## Runner phases

| Event | Jobs | Execution minutes |
| --- | --- | --- |
| merge_group | 22 | 44.45 |
| pull_request | 72 | 88.7 |
| push | 123 | 495.7 |

| Event | Runner labels | Jobs | Execution minutes |
| --- | --- | --- | --- |
| merge_group | ubuntu-24.04 | 22 | 44.45 |
| pull_request | ubuntu-24.04 | 72 | 88.7 |
| push | macos-latest | 2 | 26.066667 |
| push | ubuntu-24.04 | 115 | 414.0 |
| push | ubuntu-latest | 2 | 19.333333 |
| push | windows-latest | 4 | 36.3 |

## Sampled queue settings

Policy observation time `2026-12-01T07:56:29.286060Z`. Historical settings during the window require their own evidence.

| Ruleset | Setting | Sampled value |
| --- | --- | --- |
| 28357269 | check_response_timeout_minutes | 180 |
| 28357269 | grouping_strategy | ALLGREEN |
| 28357269 | max_entries_to_build | 6 |
| 28357269 | max_entries_to_merge | 3 |
| 28357269 | merge_method | SQUASH |
| 28357269 | min_entries_to_merge | 1 |
| 28357269 | min_entries_to_merge_wait_minutes | 1 |

## Candidate groups

| SHA | State | Seconds to green | Latest required check |
| --- | --- | --- | --- |
| `a786a4225c7308733f0e2495f886d9d641260e63` | green | 1561.0 | frontend-test |

## Queue episodes

| PR / episode | State | Candidate SHAs | Landed SHA | Queue wait seconds | Time to land seconds |
| --- | --- | --- | --- | --- | --- |
| #2336 / 1 | landed | a786a4225c7308733f0e2495f886d9d641260e63 | a786a4225c7308733f0e2495f886d9d641260e63 | 19.0 | 1588.0 |
| #2496 / 1 | merged_unattributed | Unavailable | 661fdd8d47291ccbd3913d77fc36b0fd0f0be0ff | Unavailable | Unavailable |

## Profiling leads

run start to job start includes dependency and scheduler delay.
Route mix and cache state remain unavailable. The JSON report lists observed group jobs and declared gate prerequisites.

| Job / step | Window execution seconds | Evidence |
| --- | --- | --- |
| Qodana Community from main artifacts / Qodana Community / .NET / Run strict Qodana inspection inventory | 1614.0 | https://github.com/Coglatate/Coglatas/actions/runs/46585438062/job/142431878347 |
| Main Test / Frontend / Security / Main Frontend / Run full frontend validation without rebuilding | 1407.0 | https://github.com/Coglatate/Coglatas/actions/runs/46585438062/job/142431878170 |
| frontend-test / Run frontend checks in parallel | 1388.0 | https://github.com/Coglatate/Coglatas/actions/runs/46585859720/job/142432309239 |
| Main Test / Frontend / Security / Main Security / Run isolated security runtime lanes in parallel | 1325.0 | https://github.com/Coglatate/Coglatas/actions/runs/46585438062/job/142431878301 |
| Main Test / Frontend / Security / Main Security / Run isolated security runtime lanes in parallel | 1323.0 | https://github.com/Coglatate/Coglatas/actions/runs/46589144281/job/142444285149 |
| frontend-test / Run frontend checks in parallel | 1230.0 | https://github.com/Coglatate/Coglatas/actions/runs/46590053546/job/142446213369 |
| Main Test / Frontend / Security / Main Test / Run full backend tests with coverage | 1172.0 | https://github.com/Coglatate/Coglatas/actions/runs/46589144281/job/142444285112 |
| Main Test / Frontend / Security / Main Test / Run full backend tests with coverage | 1130.0 | https://github.com/Coglatate/Coglatas/actions/runs/46585438062/job/142431878213 |
| Main Test / Frontend / Security / Main Frontend / Run full frontend validation without rebuilding | 1122.0 | https://github.com/Coglatate/Coglatas/actions/runs/46589144281/job/142444285213 |
| Qodana Community from main artifacts / Qodana Community / .NET / Run strict Qodana inspection inventory | 990.0 | https://github.com/Coglatate/Coglatas/actions/runs/46589144281/job/142444285227 |

## Latest required-check prerequisites

Delay after prerequisites includes orchestration and scheduling. Missing or dynamic runtime names remain unavailable.

| Candidate | Gate | Workflow job | Observed conclusion | Seconds after prerequisites | Evidence |
| --- | --- | --- | --- | --- | --- |
| `a786a4225c7308733f0e2495f886d9d641260e63` | frontend-test | changes | success | Unavailable | https://github.com/Coglatate/Coglatas/actions/runs/46585859720/job/142431474195 |
| `a786a4225c7308733f0e2495f886d9d641260e63` | frontend-test | frontend-build | success | 3.0 | https://github.com/Coglatate/Coglatas/actions/runs/46585859720/job/142431746642 |
| `a786a4225c7308733f0e2495f886d9d641260e63` | frontend-test | frontend-test | success | 3.0 | https://github.com/Coglatate/Coglatas/actions/runs/46585859720/job/142432309239 |

The largest observed steps are profiling leads. Compare matched routes, runner classes and cache conditions before selecting a change.

## Collection diagnostics

No collection diagnostics were reported for the requested API scope.

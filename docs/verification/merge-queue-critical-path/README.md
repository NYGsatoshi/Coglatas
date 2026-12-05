# MQ-05 retained critical-path observations

This package supports the [keep-current decision and observation
prerequisite](../../ci/merge-queue-critical-path.md). It contains measurements
from completed runs before this evidence integration, not a before/after
experiment or a native run of the new receipt machinery.

| File | Contents |
| --- | --- |
| [profile.md](profile.md) | Readable critical path, setup/lane breakdown, scanner detail and decision |
| [profile.json](profile.json) | Run/job intervals, calculations, source hashes, comparison limits and reproduction endpoints |
| [playwright-identities.json](playwright-identities.json) | Every parsed old Playwright list-reporter identity/status/duration for both selected runs |

## Source and immutable scope

The profile records its observation timestamp as `2026-12-01T12:17:31Z`.
This identifies the profile observation, not a common retrieval instant for
every source. The native job metadata comes from the separately pinned
[post-#2496 capture](https://github.com/Coglatate/Coglatas/blob/4b754a13063b141a0915a451a0aa84b15643d1ff/docs/verification/merge-queue-post-2496/capture.json).
Its `collected_at` value, `2026-12-01T08:08:46.507853Z`, is a capture
normalization timestamp; source retrieval times are defined in that package.
The earlier Security comparator uses the pinned
[baseline capture](https://github.com/Coglatate/Coglatas/blob/bc8a51b1ba3c06facd184f77ae3e3280d0f6a495/docs/verification/merge-queue-baseline/2026-12-01.capture.json).
These sources can be read from separate pinned checkouts if their PRs are not
yet present in the current checkout.

The read-only profile source inventory records the #2501 run/job API reads,
four job log reads, and the #1736 issue read. No settings, run dispatches,
reruns, merges or queue entries were changed to create these observations.
The package retains extracted metadata and list-reporter records, not complete
raw job log archives. GitHub log retention may limit a later fresh retrieval.

| Route | Run / attempt | Immutable workflow head | Observed frontend checkout |
| --- | --- | --- | --- |
| Native merge group | `46585859720 / 1` | `a786a4225c7308733f0e2495f886d9d641260e63` | Same candidate |
| Full PR #2501 | `46620732958 / 1` | `e708f0a265db5db4cb3b5b3fd023c993c477e1bf` | `3f7e48ccb9cd91b31b1ba14c4850e25cb646334e`, synthetic merge into `786cd31d978c1babb672b0df3171940fde5fa02c` |
| Earlier full Security comparator | `46576525250 / 1` | `1aab6630b2fb1de0c01f5392f54cbe37bce43f79` | Not separately extracted |

The native route was frontend-bound; the full PR was Security-bound. There is
one observation for each selected route. Different sources, workloads, seeds
and unmeasured physical resource conditions prevent a causal performance or
savings comparison, even though selected image/cache metadata matches.

## Packaging and integrity

The identity appendix was reformatted losslessly with one array record per
line. Parsed JSON equality with its source was checked. No identities, statuses,
durations, ordinals or comparison flags were removed or changed.

The structured profile changes only source-path portability, its appendix
filename, capture timestamp explanation, and the distinction between current
retry/skip observation policy and future optimization qualification. All job
intervals, totals, scanner details, identities and measured conclusions are
unchanged. The readable profile applies the same portability/qualification
wording and links to this package.

| Packaged file | Bytes | SHA-256 |
| --- | ---: | --- |
| `profile.json` | 44,113 | `ee31b625ae0f04b97a41dbd10f471da2c83f88416a722da3140916ebe9aeca6b` |
| `playwright-identities.json` | 280,121 | `901962c3ba54a9154d23b3926b076f36c78e38160e380129e117d2f369222cac` |
| `profile.md` | 12,337 | `e29dc6d505677c9b91b5a7fd062010fa7e80515a052805d7650f934974fa81a3` |

The source JSON hashes were
`e71be8def94136644b0a63eea3e48499eef8fd14f84f1e1df08de682c6e698e8`
for the structured profile and
`1ad8c9c0c7f55f6c1725dd02cfcd2f2302852814e6fffdc051c5819e317c0932`
for the identity appendix. Those hashes identify the pre-packaging inputs;
the packaged hashes above identify the reviewable repository files.

## Reproduction

From the repository root, inspect source objects without changing branches:

```bash
git show a786a4225c7308733f0e2495f886d9d641260e63:scripts/ci/run-frontend-parallel.sh
git show e708f0a265db5db4cb3b5b3fd023c993c477e1bf:scripts/ci/parallel-lane-lib.sh
git show 4b754a13063b141a0915a451a0aa84b15643d1ff:docs/verification/merge-queue-post-2496/capture.json
```

The profile's `sources.live_api_queries` lists exact read-only API endpoints.
Run/job metadata uses `/repos/Coglatate/Coglatas/actions/runs/<run-id>` and
its `/jobs?filter=all&per_page=100` endpoint; logs use
`/repos/Coglatate/Coglatas/actions/jobs/<job-id>/logs`. Compare attempt 1 and
the immutable heads above. A later rerun is not an interchangeable source.

This bounded local replay verifies the retained job arithmetic and observed
identity/status comparison without network access:

```bash
python3 - <<'PY'
from datetime import datetime
import json
from pathlib import Path

root = Path('docs/verification/merge-queue-critical-path')
profile = json.loads((root / 'profile.json').read_text())
identities = json.loads((root / 'playwright-identities.json').read_text())
at = lambda value: datetime.fromisoformat(value.replace('Z', '+00:00'))
sets = []
for label in ('native', 'pr2501'):
    sample = profile[label]
    jobs = sample['jobs']
    assert len(jobs) == 17
    total = sum((at(job['completed_at']) - at(job['started_at'])).total_seconds()
                for job in jobs)
    assert total == sample['total_job_seconds']
    gate = next(job for job in jobs if job['name'] == sample['critical_gate'])
    elapsed = (at(gate['completed_at']) - at(sample['run']['created_at'])).total_seconds()
    assert elapsed == sample['critical_path_seconds']
    assert sum(item['seconds'] for item in sample['critical_chain']) == elapsed
    rows = identities['profiles'][label]['entries']
    assert len(rows) == 474
    assert {row['ordinal'] for row in rows} == set(range(1, 475))
    assert len({row['identity'] for row in rows}) == 474
    assert sum(row['status'] == 'passed' for row in rows) == 461
    assert sum(row['status'] == 'skipped' for row in rows) == 13
    sets.append({(row['identity'], row['status']) for row in rows})
    print(label, 'job seconds:', total, 'critical path:', elapsed, 'observed records:', len(rows))
assert sets[0] == sets[1]
assert identities['comparison']['coverage_equivalence_proven'] is False
print('Retained arithmetic and observed identity comparison pass; qualification remains unproven.')
PY
```

These checks do not regenerate canonical `TestCase.id` discovery, prove missing
retry events could not occur, authenticate producer archive bytes, or qualify
the new receipt integration. Current skips/retries remain configured and are
recorded by the new observation. Their acceptability for a future optimization
experiment requires separate exact-source review and repeated matched runs.

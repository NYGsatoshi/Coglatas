# Coglatas naming policy enforcement

`LegacyNameGuard` runs on every pull request, ordinary branch or tag push,
merge-group check request, and manual dispatch. Pushes to GitHub's synthetic
`gh-readonly-queue/**` branches are excluded from the push trigger because the
same candidate is audited by the `merge_group` run. Concurrency is isolated by
event, and merge groups use their candidate SHA without cancelling running
checks. The guard tests and full checkout audit remain mandatory in each run.
Run it locally with `python scripts/ci/check-coglatas-rename.py`; run the
regression suite with `python scripts/ci/test-coglatas-rename.py`.

The policy expression `[Aa][Ii][Pp]|[Nn][Yy][Gg]` uses explicit ASCII case
classes to detect retired product initials and every longer identifier containing
them. Each character class implements case matching directly. The expression is
readable policy syntax, with no encoding or assembled product names. The guard,
its tests and this document are scanned by the same policy as other files.

Paths and text are scanned through Unicode compatibility decomposition and case
folding. Combining marks and invisible formatting characters cannot split a
forbidden name; common Greek/Cyrillic lookalikes are also detected. Findings
retain original line/column locations. External identities and dependency/SRI
classification are evaluated against the original text, so normalization cannot
turn an altered spelling into an approved exact identity or digest. Regression
fixtures cover fullwidth, mathematical, circled, accented, invisible-separated
and mixed-script variants in content, hidden checkout paths and ZIP members.
Valid JSON string keys and values are also inspected after escape decoding;
escaped spellings cannot bypass the policy or gain exact-identity exemptions.

The inventory includes all tracked and nonignored untracked checkout files,
including hidden files. Deleted files and Git history are outside the current
checkout. Ignored dependency installations and build output are outside the Git
source inventory. Text is checked as UTF-8 or BOM-marked UTF-16/UTF-32. Recognized
binary assets receive path checks and are counted in the summary;
their visible pixels require a separate visual audit. Unsupported text encodings
or unknown binary formats fail closed rather than bypassing content checks.

ZIP source archives receive member-path and text-content checks without extracting
files. Nested ZIPs are checked too. A patent-like member directory inside an
ordinary archive has no exemption; only the outer checkout path can qualify for
the specification's exact legal exclusion.

<!-- coderabbit-ai-generated:v1 -->

<!-- coderabbit-ai-generated-section:v1:a092cda077ab2aa0703093938865d4fc31e66db14ee92d164a514472b6816a9d -->

Unsafe member paths, unreadable archives and unsupported text encodings fail.
The guard allows up to four archive levels and 16 MiB per member. Each top-level
ZIP shares a budget of 128 MiB in declared uncompressed member sizes and 10,000
entries across all levels. Directory entries count toward the entry limit, and
nested ZIPs count both as members and as containers for their own entries.
Exceeding either cumulative limit stops the audit with a failure.

<!-- /coderabbit-ai-generated:v1 -->

This implementation repository has **no patent-directory exclusion**. The
specification repository's policy excludes only `docs/legal/patents/` and its
descendants. Archive, evidence, migration, log and ordinary specification files
have no exemptions.

Content matches are classified only for the exact real external GitHub owner
account in explicit identity contexts and, within a valid npm lockfile, one exact
unrelated transitive dependency in dependency keys, package paths and registry
URLs, plus valid Subresource Integrity fields on dependency records resolved from
the npm registry. The root README may also embed the exact external SonarCloud
project key inside canonical HTTPS badge and summary links. Only the key's span
is classified, only for the five documented badge metrics, and never for arbitrary
pages, hosts, query extensions, local names or other repository files. Arbitrary digest-shaped metadata is not classified. Digest
algorithm, Base64 syntax and decoded byte length must all be valid. These
classifications do not exempt files or lines: another retired name on the same
line still fails. Local paths always
receive the full check. External matches are counted separately because a raw
substring search also finds these unrelated values; no dependency integrity or
ownership value is rewritten to reduce that search count.

Regression fixtures are derived from the case classes as ordinary example text
and written into temporary Git repositories outside this checkout. Tests verify
failure exit codes, case variants, longer identifiers, hidden and untracked files,
path and directory names, deletion handling, exact patent-directory boundaries,
the absence of an implementation patent exception, digest classification and the
guard's own source and archived source. There is no broad allowlist or
guard-file exclusion.

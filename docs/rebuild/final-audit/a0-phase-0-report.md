# FINAL AUDIT A0 — PHASE 0

Date: 2026-09-20. **Final status: FAIL.** Remediation required: **yes, A0R**.
Repository: `codex/rebuild-v2`, HEAD `75e0e78`; inspected the current working tree,
including pre-existing uncommitted documentation. No production observation was attempted.

## 1. Phase 0 responsibility and boundary

B20 defines Phase 0 as decision closure/baseline: F001–F045 ownership/disposition,
accepted decisions, V1 tests/trace and an operational baseline plan. Exit requires
zero unresolved decision BLOCKERs and a disposition/Phase 1 proof route for every feature.
It did not require a V2 skeleton, feature corrections, deployment, live benchmarks,
completed golden contracts or production recovery. Its rollback was documentation-only.

Continuing constraints include preserving the inventory and approved compatibility intent,
separating known defects from PRESERVE behavior, retaining V1 until an authorized removal
gate, keeping secrets/runtime data out of Git, and keeping tests away from real data and
`.env`. Later feature implementation is evidence routing here, not an A1–A10 verdict.

## 2. Governing documents actually reviewed

Read first, in order: final-audit active-state, ledger, document index in `../current/`.
The S0 Phase 0 row explicitly maps **all B00–B21** plus D22/D23/S1–S4/T/R0–R2.
The baseline set was therefore read because of that mapping, not by an assumed universal rule.
Paths below are repository-relative; the index supplies their exact titles.

| Authority read | Phase 0 application and current disposition |
| --- | --- |
| B00 `docs/rebuild/baseline/00-executive-summary.md` | Descriptive V1 defects and bounded completion claim; retained, not a requirement to preserve defects. |
| B01 `01-current-system-overview.md` | V1 startup/ownership and unmeasured host facts; retained V1 source agrees; later clean-Pi decision is distinguished. |
| B02 `02-repository-map.md` | Historical paths/dependencies/configuration; legacy files retained, later V2 additions do not invalidate historical counts. |
| B03 `03-feature-inventory.md` | All 45 distinct IDs, actors and dispositions remain; F044/F045 preserved. |
| B04 `04-command-event-inventory.md` | Eight slash commands, help, UI, HTTP/WS/timing proof targets remain routed through trace/characterization. |
| B05 `05-runtime-flow.md` | Descriptive contention/lifecycle baseline; corroborated by unchanged V1 entrypoint/DB/music paths. |
| B06 `06-data-model.md` | Legacy six-table/snapshot/backup meaning and user-global favorites remain recorded; no real data opened. |
| B07 `07-external-dependencies.md` | Dependency inventory and future adapter/pinning obligations retained; present requirements and pyproject inspected. |
| B08 `08-business-rules.md` | PRESERVE versus approved corrections resolved in D22/D23/FR modes; no feature dropped from trace. |
| B09 `09-performance-reliability-audit.md` | Original defect/proof obligations retained; historical tests explicitly do not establish all target reliability properties. |
| B10 `10-architecture-problems.md` | V1 coupling is descriptive; target boundaries are later implementation obligations. No V1 removal required by A0. |
| B11 `11-prd.md` | Scope/non-goals, complete feature trace and data protection; decision/trace artifacts present. Test isolation exception below. |
| B12 `12-functional-requirements.md` | FR-001–050 and accepted modes retained; feature-to-FR trace exists for all 45 features. |
| B13 `13-non-functional-requirements.md` | Security/testability/architecture intent retained; proposed SLOs not recast as Phase 0 measured evidence. |
| B14 `14-target-architecture.md` | Accepted modular monolith/two-process/ownership decisions represented in ADRs and current package/deployment boundaries. |
| B15 `15-async-concurrency-design.md` | Bounded ownership and race proof plan retained; exact initial capacities remain proposals, not A0 performance results. |
| B16 `16-error-handling-policy.md` | Typed errors, responder ownership and commit/cancellation proof obligations retained in decisions/trace. |
| B17 `17-observability.md` | Safe telemetry and baseline-measurement plan retained; no claim that A0 measured production metrics. |
| B18 `18-security-review.md` | Secret separation and privacy decisions retained; tracked runtime artifact check clean; test `.env` isolation is deficient. |
| B19 `19-testing-strategy.md` | Explicit no-real-`.env`/DB/SQL/log/cache testing rule: **not satisfied** by default test collection; A0-M1. |
| B20 `20-migration-plan.md` | Phase 0 exit, future-phase ownership and explicit deletion gates retained. |
| B21 `21-target-repository-structure.md` | Proposed layout is not a Phase 0 implementation deliverable; later src/platform/storage/composition structure is compatible evolution. |
| D22 `docs/rebuild/current/open-questions.md` | Q-B01–08 accepted; product/engineering decisions and deferred measurements distinguished. |
| D23 `docs/rebuild/current/architecture-decision-log.md` | ADR-001–015 accepted; scoped ADR-016/017/018/022/023 evolution reviewed. |
| S1 `docs/product-spec.md` | Compatibility/data boundaries reviewed, including explicitly dated Watch refresh acceptance and V1-era descriptions. |
| S2 `docs/system-design.md` | V1 overview/startup/state map reviewed as descriptive baseline. |
| S3 `docs/operations.md` | Host/secret/backup and legacy procedure sections inspected only; no commands executed. |
| S4 `docs/music-engine-rebuild-plan.md` | Earlier media-backend plan and deferred direct-backend deletion; historical, not current removal permission. |
| T `docs/rebuild/current/requirement-test-trace.md` | Original 45-row trace, coverage summary and relevant later overlays inspected and compared with Git. |
| R0–R2 | `docs/rebuild/baseline/README.md`, `docs/rebuild/README.md`, and `docs/rebuild/current/current-plan.md`: frozen/current/report routing and audit gate inspected. |

Only B00 has its full directory repeated in the table; B01–B21 share that directory.
Direct cross-reference: Phase 7 music contract PRESERVE section, to distinguish saved volume,
default 0.5, no new volume UI and legacy snapshot compatibility from later implementation details.
No later phase was independently audited and no entire Phase 10 history was reread.

## 3. Historical report verification

Canonical report: [Phase 0 report](../phases/phase-00/phase-0-report.md).
Original commit `268aaf5e7d774c2b7891272589de3126c16ff683` contains
`docs/rebuild/25-phase-0-baseline.md` and the original numbered 00–24 documents.
Its 28 changed files are documentation/CHANGELOG only: no runtime, tests, schema,
dependencies or premature `src/discordbot` skeleton. Current branch name matches the report.
Git cannot independently prove the historical moment at which the branch was created.

Original trace has exactly 45 unique rows, with `PARTIAL 25`, `GAP 18`, `COVERED 1`,
`CORRECT-GAP 1`, matching the reported summary. The original 20 test/fixture files are
retained. `git diff 268aaf5 -- main_bot.py database_manager.py cogs/ tests/test_*.py
tests/conftest.py` is empty. The source and representative assertions corroborate the
reported V1 deficiencies and narrow coverage: DB startup gate, retry at 3/8 seconds,
third-failure skip, atomic snapshot failure preservation, and synthetic encrypted recovery.

The reported two runs of 130 tests (3.51s/3.52s) are historical receipts, not independently
recovered execution transcripts or fresh A0 results. Their numerical PASS does not establish
credential isolation. The report's temporary DB/backup claim is supported, but its isolation
review omitted the collection-time dotenv path described in A0-M1. This omission was already
present at Phase 0; it is not a later introduced regression.

Commit `bc4d65b` moved the original documents to baseline/current/phases and adapted links.
The report's later Pi wording is explicitly attributed to Phase 1. The frozen baseline has
no subsequent changes under its current path. The separately unavailable original master
prompt is not invented as evidence: D22/D23 and the historical commit retain the accepted
decisions, sufficient for this scoped audit without a BLOCKED result.

## 4. Current implementation and data boundary inspected

- V1 `main_bot.py`, `database_manager.py`, music core/state store and retained `cogs/`/legacy
  scripts: unchanged from Phase 0. The undefined autoplay extractor and consume-on-parse
  snapshot path are intentionally retained historical defects, not A0 requests to fix V1.
- `tests/conftest.py`, baseline startup/DB/retry/snapshot/environment/script tests,
  characterization metadata and representative music corrective tests; current document and
  architecture tests. Assertions were read, not inferred from filenames or historical PASS.
- `pyproject.toml`, requirements files, `.gitignore`, Git tracked-file inventory, V2 import
  boundary check and systemd `ExecStart` declarations. V2 launch uses `deploy/launch.py`, not
  the retained V1 entrypoint. This is source evidence, not a fresh host observation.
- `git ls-files` found no tracked `.env*`, DB/SQLite, SQL, log, music snapshot or `data/*`
  files. This is a path/artifact check, not a claim of an exhaustive content secret scan.
  No actual `.env`, DB, SQL backup, logs, credentials or preservation contents were opened.

## 5. Later-phase regression and supersession review

| Change | Classification and evidence |
| --- | --- |
| Clean Pi/OS/network target replaces unknown hardware and old co-hosted workload | Explicit later authority: ADR-016 and the report's attributed Phase 1 amendment. No invented historical measurement. |
| Platform/storage/features/deployment added under `src/discordbot` | Compatible evolution of B20's subsequent phases and ADR-017 onward; V1 remains intact, and the checked V2 import rule rejects legacy runtime dependencies. |
| Characterization then V2 corrective tests/overlays added | Compatible evolution; Phase 0 never required every gap to be closed at its exit. Original baseline test files have not been weakened. |
| Phase 7 rewrote 19 rows inside the nominal historical trace | Minor documentary drift A0-N2; no missing feature, approval mode or proof route. |
| Watch refresh acceptance | Explicitly dated 2026-09-20 product decision, also routed by S0; does not erase 30s/5s/no-login/master-close intent. No live acceptance rerun. |
| V1 media plan versus V2 rebuild; old local operating instructions | Historical-only/superseded routing. R0/R1/S0 distinguish retained V1 documents from current V2 contracts; preservation is intentional, not duplicate active authority to execute V1. |
| New current/audit documents and handoff export | Compatible additions; stale exact-set/link test now fails, A0-N1. Export is not normative evidence. |

ADR-022's direct fallback window wording is distinct from ADR-014's minimum V1-compatible
rollback retention. No legacy deletion occurred in inspected Git paths; this audit does not
infer deletion authorization from either wording. No material *later-introduced* Phase 0
regression was established. The material defect is inherited test isolation.

## 6. Focused test/evidence validity

Only reviewed offline tests were executed with bytecode and pytest cache writes disabled,
external plugin autoload disabled and the existing asyncio plugin explicitly loaded.
Autouse fixture output goes to a pytest temporary directory; it writes a synthetic empty
backup fixture, never repository/production data. No broad functional suite was rerun.

| A0 execution | Actual result | Meaning / limit |
| --- | --- | --- |
| `tests/architecture/test_rebuild_documentation.py` + `tests/characterization/test_trace_metadata.py` | **2 failed, 1 passed**, 0.21s | Exact-set inventory stale; link scan reports 82 entries; characterization metadata present. Metadata alone proves no feature behavior. |
| `tests/test_test_environment.py` + `tests/architecture/test_import_rules.py::test_inward_layers_cannot_dispatch_storage_or_import_legacy_runtime` | **3 passed**, 0.20s | Temporary DB/backup paths and ignored state entries verified; static V2 legacy-import prohibition holds for checked imports. |
| Intercepted V1 import probe | Repository `.env` load attempt observed exactly once; intercepted before read | Replaced `dotenv.load_dotenv` with a recording function that raises immediately, then used `runpy.run_path` with a non-main name. No bot creation or dotenv content access. |
| Read-only trace/link analysis | 45/45 unique IDs in inventory/original/current trace; original counts match | Excluding export, the link checker reports one canonical heading-anchor mismatch, in current-plan's Phase 10 verdict link; all canonical target files exist. Remaining 81 failures are in export material. |

Original shell assertions are static script checks, not deployment or backup execution proof.
The autoplay characterization explicitly injects the missing V1 extractor with `raising=False`:
it tests intended selection logic, not repaired V1 wiring. Later V2 implementation evidence is
separately routed; neither this test nor metadata is accepted as proof of a fixed V1 runtime.
Missing A0 regression protection: a test that forbids real dotenv access during collection,
and a trace check that distinguishes immutable baseline rows from current implementation rows.

## 7. Findings

### A0-M1 — MATERIAL — Default test collection may read real repository credentials

- **Requirement:** B19, “CI and gates”: network-free tests must never read real `.env`, DB,
  SQL, log/cache. B11 §11 and B18 secret separation reinforce the isolation boundary.
  The Phase 0 report says environment/isolation were checked before its full-suite runs.
- **Evidence:** `tests/test_main_bot.py:6` imports `MyBot` at collection;
  `main_bot.py:20–21` resolves repository `.env` and invokes `load_dotenv` at import.
  `tests/conftest.py:9–39` patches only DB/backup paths in a session fixture, after collection;
  it has no pre-import dotenv denial. The intercepted import probe confirmed the call without
  reading any secret. The same files at `268aaf5` and now are identical.
- **Effect:** absent an independently set environment opt-out, the documented default suite
  can import actual credentials when a local `.env` exists. A machine lacking that file does
  not make the test isolation contract safe. No actual credential read/leak in historical
  runs is asserted, and no production outage/data corruption is demonstrated.
- **Affected components/phases:** shared pytest bootstrap and V1-importing baseline and
  characterization tests; evidence confidence for later test runs depends on their own
  isolation setup. This is not a blanket invalidation of A1–A10 results.
- **Production risk now:** no demonstrated direct effect on active V2 production. Local/test
  credential exposure and environment-dependent evidence are the concrete risks.
- **Recommended A0R scope:** test-only pre-collection dotenv isolation, synthetic environment
  ownership, a regression that fails before any real credential file can be read, and a
  precise correction of the baseline evidence limitation. Preserve runtime behavior and
  real files; do not use production credentials. Verify focused collection/isolation then the
  safely isolated required suite. Reaudit A0 and route dependent test-evidence review to A1.

### A0-N1 — MINOR — Documentation regression checks are stale

`tests/architecture/test_rebuild_documentation.py:76` expects only four current documents;
five legitimate Phase 10B/S0 additions break it before this audit writes anything.
The recursive link check includes non-authoritative `gpt_handoff` exports, plus one canonical
verdict-anchor mismatch. This does not demonstrate loss of a required Phase 0 document;
all governing paths and Phase 0 report/decision/trace routes exist. A0R may update the test's
canonical scope/expected inventory and verify anchors without deleting exports or weakening
required-document assertions. No fixes were made here.

### A0-N2 — MINOR — Historical trace mixes baseline and later statuses

T's introduction calls the 45-row table the Phase 0 baseline, but Phase 7 changed F011–F028
and F045 to IMPLEMENTED: current counts are 19 IMPLEMENTED / 16 PARTIAL / 10 GAP.
The separately labelled historical summary remains 1/25/18/1. Original rows are recoverable
at `268aaf5`; IDs/modes/proof routes remain, so this is clarity drift, not missing coverage.
Recommend separating historical rows from later status or explicitly labeling the mixed table.

### A0-I1 — INFO — Historical/duplicate artifacts remain intentionally preserved

Legacy defects, original SLO proposals, old operational procedures and exported document
copies are not active runtime proof or cleanup permission. R1/R2 still repeat S0's initial
“all NOT_AUDITED / next A0” wording; the authoritative audit ledger and active-state now carry
the A0 result. Those other documents are outside this session's authorized write set and
were preserved. The missing original prompt remains a provenance limit disclosed by S0,
not a blocker to verifying the recorded Phase 0 decisions.

**BLOCKER findings: none. MATERIAL findings: A0-M1.**

## 8. Final disposition and change hygiene

**A0 = FAIL**, because a required safety invariant is demonstrably absent, even though
decision closure, all feature dispositions, historical source preservation and trace routing
are substantially supported. The failure is not inferred from historical test counts.

Only this report and the A0 ledger/compact active-state record were changed. Pre-existing
modified/untracked files were preserved; A1–A10 rows remain unchanged. No remediation,
runtime/source/test edit, secret access, SSH, service operation, DB operation, cleanup,
commit, staging, push or history rewrite occurred. `git diff --check` and
`git diff --cached --check` passed; the index is empty. The three untracked audit documents
were also checked explicitly for trailing whitespace. Before/after SHA-256 inventories
confirmed only the two audit-state files changed and this report was added; A1–A10 ledger
rows are identical. Git emitted only existing LF/CRLF conversion notices. Rollback of A0
is limited to these audit-document edits.

**NEXT SESSION: FINAL AUDIT A0R — PHASE 0 REMEDIATION.**

## A0R remediation appendix — 2026-09-20

**A0 remediation implemented — RE-AUDIT REQUIRED.** The A0 verdict above and ledger
remain **FAIL**. This appendix records a repair, not an independent A0V audit.

### Exact cause and scope review

A0-M1's smallest causal chains are:

1. pytest collection → `tests/test_main_bot.py` module import → `main_bot.py:21`
   → `dotenv.load_dotenv(dotenv_path=ENV_PATH)` → repository `.env`.
2. pytest collection → `tests/test_log_agent.py` (also component characterization)
   → `cogs/logging/log_agent.py:22` → the same automatic dotenv loading.

Both calls execute at module scope. `tests/conftest.py::isolated_database` is a session
fixture invoked after collection and only replaces DB/backup paths, so it cannot prevent
either call. A scoped Python-source search found these two application `load_dotenv` call
sites; backup shell code's `dotenv_values` is only inspected statically by its tests.
V2 typed configuration consumes explicit mappings/config files, with synthetic test fixtures.
No real `.env` content was inspected, and no credential leak is asserted.

### Minimal fix and deterministic evidence

- New root `conftest.py` runs before application-test collection and before the existing
  tests-directory fixture module. In the pytest process only, both public/main-module
  `load_dotenv` entrypoints short-circuit before discovery/stat/open. The normal opt-out
  environment flag is also set for child processes, but it is not the sole protection.
- Inherited application environment keys are removed by name without inspecting their values.
  Tests provide explicit synthetic mappings/monkeypatches. No replacement production token is
  supplied. The missing-token regression proves startup exits before bot construction.
- A process-lifetime Python audit hook denies direct opens of repository `.env`/`.env.*`,
  including `dotenv_values` bypasses and requested/resolved path aliases. A synthetic
  resolver regression covers a repository `.env` pointing outside the repository.
  It normalizes paths through `os.path`, avoiding the
  repository's Windows tests that replace `Path.resolve` with a file-reading symlink model.
- `tests/test_collection_environment.py` uses fresh subprocesses and source-only temporary
  repository copies. Each has a synthetic canary `.env`; an earlier audit spy detects and
  rejects canary opens. Both unprotected import paths fail collection with the expected
  detector; both protected paths finish collection and reach post-import assertions with
  no canary access. An autouse fixture marker stays absent under `--collect-only`, proving
  protection precedes ordinary fixtures. Synthetic inherited settings are removed.
- Additional synthetic bypass checks remove the opt-out variable, exercise both loader
  aliases, reject direct reads and `dotenv_values`, retain explicit in-memory parsing, and
  ensure protection does not depend on the mockable `Path.resolve` method.

The regression was first run before the guard existed: the two unsafe-canary expectations
passed and the two protected cases failed with detected synthetic opens. After the fix,
all five new cases pass. No test deliberately attempts an open of the developer's real file.

### Previous focused failures

`test_rebuild_documents_are_partitioned_without_loss` now retains the four mandatory
current documents while permitting only the named later Phase 10B/S0 additions. Canonical
relative links still require their referenced targets. Frozen baseline and phase inventories
remain checked; the final-audit report directory is checked when present.
`test_all_relative_rebuild_document_links_resolve` excludes only S0's non-authoritative
`gpt_handoff` export and preserves separate spaces in heading anchors. An anchor regression
was added. Correct anchor parsing exposed one existing monitoring link needing a second
hyphen; only that link in the Phase 10 report was corrected, preserving all pre-existing edits.
These are documentation validation repairs, not a Phase 10 audit or changed acceptance.
A0-N2's mixed historical trace was not changed in this narrow session.

### Verification receipts and limits

Commands used the existing `.venv` Python, `PYTHONDONTWRITEBYTECODE=1`,
`PYTEST_DISABLE_PLUGIN_AUTOLOAD=1`, `-p pytest_asyncio.plugin -p no:cacheprovider`.
Strict execution adds `-W error::RuntimeWarning -W error::pytest.PytestUnraisableExceptionWarning`.
No packages were installed or upgraded.

| Verification | Actual result |
| --- | --- |
| Initial safe red regression, before bootstrap fix | 2 passed / 2 failed / 1 deselected; expected canary failures in both protected cases |
| New credential regressions after first implementation | 5 passed |
| Final focused: collection-environment, test-environment, documentation, trace-metadata files | **11 passed**, 3.44s; both previous A0 failures pass |
| Final repository-wide `--collect-only` | **1,015 tests collected**, 2.11s, no collection errors |
| Full strict suite, one run | **1,006 passed / 9 failed**, 73.05s; one audioop deprecation warning |
| After repairing audit-hook interaction: new regressions + docs + filesystem/pipeline/retention tests | **24 passed**, 6.60s, strict warning flags |
| Final path-alias hardening, all 11 A0 focused cases plus filesystem/pipeline/retention | **27 passed**, 7.02s, strict warning flags |

Eight full-suite failures came from the initial audit hook recursively calling the patched
`Path.resolve`; these were repaired in the test bootstrap and verified by the focused rerun.
The remaining full-suite failure is
`tests/integration/music/test_resources.py::test_pinned_provider_and_runtime_load_without_network`:
its Deno `--version` child cannot run. Local checks confirmed `.venv/Scripts/deno.exe` is absent
and `importlib.metadata` has no `deno` distribution. This is independent of cleared application
settings: the provider derives the executable from `sys.executable`, not those settings.
No Music/runtime change, skip, dependency installation, or second full-suite run was made.
**There is no all-green full strict result for the final tree.** A0V must retain this limitation.

### Production preservation, hygiene and handoff

Only pytest bootstrap/tests, their README/CHANGELOG notes, the single documentation anchor,
and this report/compact active-state were changed. Runtime, DB/schema, deployment, systemd,
Music/TTS/Watch, production config, backups and preservations were not changed. No SSH,
production command, secret read, cleanup, force/rebase/history rewrite or push occurred.
The test changes are separate local commits: `cc91522` (collection isolation), `4902d01`
(canonical documentation checks), and `96ce994` (credential-path alias hardening).
Pre-existing document changes were excluded
from staging using exact index patches. The audit documents retain their pre-existing local,
untracked status. The ledger was not edited; A1–A10 are untouched.
Final `git diff --check` and `git diff --cached --check` passed; index empty. The two
untracked audit documents were checked separately for whitespace. Staged diff reviews
contained only the six intended source-controlled test/document files, no credential,
DB/log/backup artifact or runtime source. Existing user changes remain unstaged.

Rollback: revert the three A0R implementation/document-check commits to undo their changes;
the credential-safety protection would then be absent. Audit history should remain available.
Independent **A0V** must verify the original A0 contract and repaired finding before changing
the ledger to PASS. A0R does not start A0V, A1, Integrated Audit or Phase 11.

**NEXT SESSION: FINAL AUDIT A0V — PHASE 0 RE-AUDIT.**

## Independent Re-Audit / Closure — A0V, 2026-09-20

**Current A0 status: PASS. Original A0 FAIL remains historical above.**
Audited working tree at `96ce994`, including existing local documentation; this is an
independent inspection and execution, not adoption of A0R's reported PASS.

### Contract and implementation re-established

B20's Phase 0 row requires decision closure, F001–F045 owner/disposition, V1 test/trace
and an operational baseline plan; exit is zero decision BLOCKERs and all feature proof
routes. D22 Q-B01–08 and D23 ADR-001–015 record accepted decisions. B03 and T's primary
trace section each retain 45 unique feature IDs; FR/mode/test/future-proof columns are
populated. B11/B18/B19 retain the real-data/credential boundary. B00–10 describe V1;
B11–21 govern the staged target, not an obligation to complete every later feature at
Phase 0. The Phase 0 report's 130-test receipts remain historical, with the original
isolation limitation preserved above. V1 main/database/cogs and tests/conftest.py have
no HEAD difference from `268aaf5`; retained defects are not newly required corrections.
R0's frozen/current split and canonical document checks support current mapping.
ADR-016 explicitly supersedes the old Pi context; S1's dated 2026-09-20 user decision
supports Watch refresh acceptance. Neither is silent contract drift or fresh live proof.
A0-N2's mixed trace wording and stale initial S0 routing remain non-material; exports
are not current authority. No new missing decision, feature, proof route or BLOCKER found.

Inspected A0R commits `cc91522`, `4902d01`, `96ce994` and current assertions. Both original
module-scope loaders (`main_bot.py:21`, `cogs/logging/log_agent.py:22`) still precede ordinary
fixtures. Root conftest now installs the audit hook and no-op loader aliases before those
imports, removes inherited application settings by name, and checks lexical and resolved
credential paths through os.path. Runtime loaders are unchanged. Synthetic subprocesses
copy source only, use a pre-guard canary detector and prove that fixture setup never ran.
Both unprotected controls fail on the expected attempted synthetic open; both protected
cold imports succeed without access. Direct-read/dotenv_values bypasses fail closed, even
without the opt-out flag or with patched Path.resolve. Explicit in-memory config still works.
No real credential file was opened to establish these results. **A0-M1 is closed.**

### Independent execution receipts

Used existing `.venv` Python, `PYTHONDONTWRITEBYTECODE=1`,
`PYTEST_DISABLE_PLUGIN_AUTOLOAD=1`, `-p pytest_asyncio.plugin -p no:cacheprovider`.
Focused execution used both RuntimeWarning and PytestUnraisableExceptionWarning as errors.
Reviewed temporary DB/backup paths, fake services and child cleanup before execution.

| A0V execution | Result |
| --- | --- |
| collection-environment, test-environment, rebuild-documentation, trace-metadata, operations filesystem/pipeline/retention files | **27 passed**, 6.61s |
| Included cold/negative-control/direct-access regressions | **5 passed** within the group |
| Previous `test_rebuild_documents_are_partitioned_without_loss` and `test_all_relative_rebuild_document_links_resolve` | Both **PASS**; inventories/required targets retained, export-only exclusion and heading regression inspected |
| Repository-wide `tests/ --collect-only -q --tb=short`, exactly once | **1,015 collected**, 2.09s; no collection errors/credential output; existing audioop deprecation warning only |
| `tests/integration/music/test_resources.py::test_pinned_provider_and_runtime_load_without_network`, strict, offline | **1 failed**, 0.40s, at Deno child startup on line 178 |

### Disposition of all nine previous full-strict failures

The original full result remains **1,006 passed / 9 failed**; no second full run or clean
full-suite result is claimed. Current guard uses os.path rather than the Path.resolve
method replaced by Windows filesystem tests, eliminating the recursive file-open cause.
Every formerly affected case was executed in the 27-case strict group:

| File under tests/integration/operations | Original failing case | A0V |
| --- | --- | --- |
| test_filesystem.py | test_atomic_pointer_and_protected_cleanup | PASS |
| test_filesystem.py | test_symlink_switch_failure_keeps_old_pair | PASS |
| test_filesystem.py | test_incomplete_or_mutated_release_cannot_activate | PASS |
| test_filesystem.py | test_cleanup_rejects_nested_link_escape | PASS |
| test_pipeline.py | test_real_local_pipeline_with_synthetic_db_and_fake_services[False] | PASS |
| test_pipeline.py | test_real_local_pipeline_with_synthetic_db_and_fake_services[True] | PASS |
| test_retention.py | test_cleanup_preserves_current_rollback_window_and_counts_venv | PASS |
| test_retention.py | test_reboot_incomplete_release_is_never_current_and_can_be_cleaned | PASS |

The ninth case is the Music provider/runtime test named above. It runs local yt-dlp and
Deno `--version` and checks pinned distribution versions. Deno supplies the provider's
JavaScript runtime; its path is derived from sys.executable, independent of cleared app
settings. Independent metadata/executable checks confirm the `deno` distribution and
`.venv/Scripts/deno.exe` are absent. `requirements.txt` requires `deno==2.9.7`,
requirements-dev includes it, and README requires installing requirements-dev before tests.
**This test is required, not optional, and the local environment does not satisfy the
standard-suite prerequisites.** No skip, installation, requirement waiver or documentation
change was made. Restore the declared environment and rerun the affected/broader required
gate before claiming full-suite success. This is retained as an unresolved environment
prerequisite for later Music/tooling verification, without auditing that phase here.

It does **not** block A0: B20's specific Phase 0 exit is decision/disposition/baseline/proof
planning, not the future Music runtime implementation or a green present-day whole-project
suite. Those Phase 0 artifacts remain complete and the continuing credential invariant is
independently verified. Dependency declaration and README agree, so this is not material
Phase 0 document drift. A0 PASS neither certifies the current environment nor waives later
strict-suite gates. No further **Phase 0** remediation is required.

### Boundaries and hygiene

Only this closure appendix, compact audit active-state and Phase 0 ledger row are changed
by A0V. Original FAIL history and A1–A10 remain intact. No runtime/test/dependency change,
real credential/data access, production contact, service action, package installation,
commit, push, cleanup or history rewrite. Audit-document rollback is limited to these
three edits. Final whitespace and before/after file-inventory checks verify this boundary.

**NEXT SESSION: FINAL AUDIT A1 — PHASE 1.** A0V stops; A1 is not started.

# Source verification and historical records

[Current verification tools](../../local-tooling.md) cover source checks.
The [ARM64 dependency record](../final-audit/arm64-dependency-artifacts-20261009.md) only describes the pins at the date of the audit. Recheck extras and installed imports for every target.
Use `git ls-tree -r bf13912 -- docs/rebuild/final-audit` for past reports.

## Counts and master orchestration authority

The original audit count covers the 22 numbered baseline documents B00–B21 and two decision documents D22–D23. Later reports and operating runbooks are indexed separately. B20 defines the phase sequence and its exit and rollback gates. Operator-held handoff material is referenced by its original path for offline lookup.

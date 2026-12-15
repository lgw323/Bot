# Normal deploy

For the paired production services use [approved operator tools](approved-operators.md). The procedures below are historical or staging references.

For updates to the current installation, follow the [approved code rollout](../../docs/operations.md#승인한-코드-배포). It uses the installed standalone backup and verifies the new bundle before switching both services. The pipeline below describes the original deployment procedure.

## Installed formal release: 2026-10-18

The October operation was documented in the [formal-release closeout](../../docs/rebuild/current/formal-release-closeout-20261018.md#current-deployment-and-code-only-rollback-runbook). Exact installed6ce25d2/bd1ffa activation completed; both services returned live/ready true. The owner stopped additional predeployment tests and accepted the residual risk; those tests are not pending release gates. No fresh backup, rebuild or retention cleanup ran. Prior scoped recovery evidence is reused, not a new PASS.

The command block below is the generic pipeline, not a command to repeat this successful release. In particular `ops cleanup` is **not authorized** by the release or this runbook update. The one-shot formal launcher is spent. Future deployment or deletion must use its requested scope; protect8e/6ce and latest data.


Precondition: common ops wrapper, reviewed explicit 40-hex commit, matching sealed ARM64 wheelhouse,
healthy same-version pair and sufficient disk. Source mirror/auth and update policy are operator-owned.

```sh
ops deploy --revision "$APPROVED_COMMIT" --policy /etc/discordbot/update.json --wheels /var/lib/discordbot/wheels
ops health
readlink -f /opt/discordbot/current
ops cleanup
```

The pipeline acquires the shared kernel lock before source preparation, creates a release-local venv,
verifies hashes/tests/data, captures an online encrypted backup, publishes an immutable manifest, stops
both services (including Music checkpoint), verifies stop results, captures the quiescent backup,
atomically switches current, starts both, and checks readiness/smoke before success audit.

Automatic update runs this same path with `--revision policy`, fetching only the explicit configured
branch. An unchanged release validates the manifest and records an unchanged result without restarting.
Daily 03:00 KST with up to 30 minutes jitter is an initial conservative proposal; it is not enabled in
Phase 8. Manual requests use the same operation lock and pipeline; their local inbox timer has no
network polling. The Discord application boundary is implemented but no production button is wired.

If the inbox remains `in_progress` after a crash, the timer deliberately does not replay it. Stop the
manual timer, acquire the operation lock through an operator recovery procedure, reconcile both
service identities and deployment/restart audit, then archive the uncertain request and record the
operator resolution before accepting another request. Never relabel uncertainty as success. The last
1,000 hashed receipts prevent recent duplicate delivery; this is a bounded replay window.

Postcondition: audit `deployment/ok`, matching readiness identity, retained previous release and
verified backup. Cleanup keeps current/rollback/activation targets, four recent releases and every
published release younger than seven days. Sixteen release directories block new builds rather than
discard protected history. Candidate failure never mutates current or its venv. A long deployment
must finish within its 30-minute systemd budget, including bounded recovery; inspect failures before retry.

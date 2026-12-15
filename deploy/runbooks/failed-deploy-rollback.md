# Failed deploy rollback

For the paired production services use [approved operator tools](approved-operators.md). The procedures below are historical or staging references.

## Historical retained code-only return: 2026-10-18

[Exact identities and five-step rollback procedure](../../docs/rebuild/current/formal-release-closeout-20261018.md#current-deployment-and-code-only-rollback-runbook) govern the completed formal release. Active6ce25d2/bd1ffa and retained8e9018d4/3dac82 are the exact releases. The approved startup fallback selected the retained installed code under the same operation lock, after stopping the pair and excluding writers, without replacing latest DB/WAL/Music; it was not needed or exercised. Both current live/ready observations passed.

For a future requested incident, bind a fresh invocation to current identities/compatibility, stop only Discord/Watch with controlled writers excluded, retain latest files in place, activate the exact retained release with ReleaseStore, restart/observe and restore original timer activity. Protect Supper/Moving/Cloudflare and both release artifacts. The expired formal launcher must not be replayed. The generic `ops deploy --revision` below includes rebuilding/testing/backup/retention and is **not** the approved code-only shortcut. Older data restoration needs its own exact approval; never replay a stale backup merely to return code.


Precondition: deployment exited nonzero or the two readiness identities disagree. Freeze further
updates. Preserve safe audit, activation/rollback metadata, manifests and encrypted backup evidence.

```sh
readlink -f /opt/discordbot/current
curl --fail --max-time 3 http://127.0.0.1:9010/health/ready
curl --fail --max-time 3 http://127.0.0.1:9011/health/ready
sudo systemctl show discord-bot watch-web -p ActiveState -p Result
```

The pipeline attempts rollback only once, verifies previous code/venv and live DB compatibility, then
rechecks both readiness/smoke responses. A failed rollback leaves services stopped where stop can be
confirmed; `failed_stop_unconfirmed` means even that guarantee was not established. Audit storage
failure never becomes success. Do not loop deploy/rollback automatically.

If the current data ledger is compatible with the reviewed previous release, deploy its exact commit
through `ops deploy --revision "$PREVIOUS_COMMIT" --policy /etc/discordbot/update.json --wheels "$PREVIOUS_WHEELHOUSE"` using the retained matching
wheelhouse. For an older V2 validator that rejects ledger 5, code-only rollback is invalid. Use the
separately approved pre-migration DB candidate and that release's recovery tooling/runbook; do not
down-migrate the live DB. V1 readers ignoring additive metadata does not imply old V2 validator safety.

Postcondition: one verified release runs in both processes, or a clearly reported stopped/unconfirmed
failure awaits operator action. Production data restoration still needs the PHASE 10 gate.

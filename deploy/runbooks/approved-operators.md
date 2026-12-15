# Approved Bot and Watch operator tools

This procedure covers the paired services on the existing ARM64 host. It assumes schema 5, Python 3.12, the locked wheelhouse, an installed independent backup runtime and the existing approved update and manual timers. Obtain authorization for host changes, releases, rollback or data recovery separately. Do not replay initial activation scripts or replace a live unit with the generic staging template.

## Verify and stage offline

Run from the repository root. The first command checks the byte pins and reproduces the backup preservation changes in a temporary folder. The second also verifies the externally retained ARM64 archive and writes nine operator files to a **new** local review directory. Neither command connects to the Pi.

```powershell
python -IB deploy/tools/build_operator_assets.py
python -IB deploy/tools/build_operator_assets.py --runtime $RuntimeArchive --output $NewReviewDirectory
python -B -m pytest scripts/tests/test_operator_assets.py scripts/tests/test_release_hooks.py scripts/tests/test_promote_approved_from_pc.py
```

On Linux also run `python3 -B -m pytest scripts/tests/test_release_slots.py scripts/tests/test_approved_fix_promotion.py`. The backup test uses temporary SQLite data, generated keys and local Git fixtures. It loads the preservation adapters only in a child interpreter.

- Review [operator-pins.json](../tools/operator-pins.json) against the approved inputs before use. Keep LF for the launcher, worker and rotation scripts. The installed manage.py and restore_previous.py contain mixed line endings, so Git preserves their bytes unchanged. A checkout with changed bytes must fail validation. Changing a script requires reviewing all dependent pins, including the worker and archive helper embedded in the controller and restorer.
- The ARM64 archive is separate. The delta in `backup_rotation/preserve.patch` reproduces the verified adapter sources for tests. It does not rebuild Python, installed wheels or the rest of the runtime. Never apply it to application sources in place. The approved application worker rejects changes to deployment, recovery, storage or packaging contracts. Operator tools, scripts and runbooks remain outside the code-only bundle.
- Keep approved bundles, host keys, credentials, configuration, deployment receipts, archives, checkpoints and logs outside this repository. The static tool manifest contains only reviewed digests.

## Authorized operator installation or replacement

1. Record the effective units, timer states, both release identities, verified backup marker and previous tool hashes. Check no job, manual request, pending rotation or promotion is active. Use the existing controller lock followed by the operations lock. Never unlink either lock. Preserve the prior working tools and drop-in outside the release tree for rollback.
2. Compare each staged hash and file type before publishing. The lifecycle directory is `/opt/pi-rollback/discordbot-watch`, root-owned with group discordbot and mode 0750. Keep its existing `slots/`, `active.json`, transaction files and history. Install only the five reviewed Python files as root-owned 0644 and their matching `code.json` as root:discordbot 0640. Use temporary siblings and atomic replacement under the locks. Publish the manifest last. Do not replace a directory containing state.
3. On the existing independent runtime verify the pinned adapter digests under `/opt/discordbot-backup/releases/v1-f60e366ea4864486`. Install just the two staged rotation scripts under `/opt/discordbot-backup/rotation-v1` as root-owned 0644 with a root-owned 0755 parent. Run its Python 3.12 as the deployment user with `-IB /opt/discordbot-backup/rotation-v1/backup.py --offline-import-check`. Stop if the runtime, credentials binding, operation lock or verified remote marker is missing.
4. Compare the staged drop-in with `/etc/systemd/system/discordbot-backup.service.d/99-rotation-v1.conf`. It replaces ExecStart only. Preserve the deployment user, existing credentials, post-run status publisher, 180-second timeout and timer. After an authorized change, reload systemd, inspect the effective settings and release the locks. A live backup or service switch requires its own authorization. If validation fails, restore the previous matched code and configuration set, reload if required and verify again. Never roll back database contents to correct a tool installation.

## Approved code promotion and rollback

1. Compare the active manifest and health of both services with the approved bundle ref, wheel lock, predecessor receipt and timer source. Check the backup service uses the independent rotation entry point. Prepare a new standalone bundle with `build_approved_bundle.py --previous <prior-bundle> --candidate <reviewed-public-commit> --output <new-bundle>`. An unchanged projection needs no promotion. Check the resulting private approved ref and digest independently.
2. Invoke `deploy/tools/promote_approved_from_pc.py` from an interactive terminal with Python `-IB`. Supply mode `promote`, the reviewed `--bundle`, explicit full `--previous` and `--commit` private identities, `--sha256`, pinned `--host`, `--host-key-alias`, `--known-hosts`, `--identity` and a new `--receipt`. Never depend on the historical default predecessor. For code rollback use mode `rollback` with the same approved input pair. Keep the independent receipt.
3. On connection loss use `observe --job <job>` with the same host pins first. A missing prior install is restored with `hydrate` before the pair is stopped. Both versions are checked, timers paused and a fresh independent backup confirmed before switching. Preserve any failed build or interrupted transaction until reconciled. An interrupted forward switch recovers the predecessor without archiving the failed candidate.
4. On success verify both live and ready identities, current pointer, approved source, all timer states, a single installed release, one verified predecessor in the active slot and no pending work. The healthy pair stays live if `finalize` fails. Reconcile the failure and repeat the same authorized request only when the settled direction, source and target still match. This retries cleanup without a second cutover. Keep deployment records and the database separate from release cleanup.

## Scheduled backup checks

Confirm the operation lock, 10 GiB minimum free space, more than 4,096 free inodes, complete encrypted pairs, latest pointer and previous verified marker. The 65-entry local ceiling is independent of release count. Preserve prior copies through normal publication, independent download and isolated restore. Verify the newest marker, unchanged prior bytes, pair integrity and remote readback before rotation.

Keep 24 local pairs. The remote tree retains the union of the latest 90 pairs and one latest pair per most recent 30 UTC backup dates. Git history remains intact. More than one local or two remote expirations per schedule requires review. On failed publication, an incomplete pair or `remote-work/rotation.pending`, stop and reconcile the plan, completion marker and digests. Never force-push, bypass a pending transaction or restore over the operating database as part of routine rotation.

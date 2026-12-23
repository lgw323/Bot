"""Synthetic admission and reverse compatibility. No service credentials or network."""
import copy
import json
from pathlib import Path
import runpy
import pytest

TOOLS = Path(__file__).resolve().parents[2] / 'deploy/tools'
host = runpy.run_path(str(TOOLS / 'worker_transaction.py'))
panel = runpy.run_path(str(TOOLS / 'worker_panels.py'))
pc = runpy.run_path(str(TOOLS / 'worker_deploy.py'))


def test_upload_entry_compiles():
    compile(pc['LOADER'], 'verified-loader', 'exec')


def test_missing_or_active_voice_blocks():
    idle = dict(current_song=None, voice_channel_id=None, queue=[])
    assert host['idle_music']({'guild': idle})
    for data in ({}, None, {'guild': {}}, {'guild': idle | dict(queue=[1])},
                 {'guild': idle, 'other': idle | dict(voice_channel_id=1)},
                 {'guild': idle | dict(current_song={'title': 'fixture'})}):
        assert not host['idle_music'](data)


@pytest.mark.parametrize('kind', ['Log', 'Codex', 'Incident'])
def test_legacy_cards_require_ownership_generation_and_no_mentions(kind):
    nonce = 'a' * (32 if kind == 'Incident' else 24)
    title = panel['TITLES'].get(kind, 'incident')
    ids = {'Log': ['ops:v2:service', 'ops:v2:refresh'], 'Codex': [], 'Incident': ['panel:latest']}[kind]
    buttons = [dict(type=1, components=[dict(custom_id=i, type=2)]) for i in ids] or [
        dict(type=1, components=[dict(type=2, style=5)] * 2)]
    footer = 'DiscordBot · 사건 기록' if kind == 'Incident' else 'KST · 패널: ' + nonce
    body = dict(title=title, footer=dict(text=footer), image=dict(url='fixture'),
                fields=[dict(name='id', value='Correlation ID\n`' + nonce + '`')])
    message = dict(embeds=[{}, body], attachments=[{}], components=buttons)
    with pytest.raises(ValueError):
        panel['legacy'](copy.deepcopy(message), kind, 'b' * len(nonce))
    patch = panel['legacy'](message, kind, nonce)
    assert patch['attachments'] == [] and patch['allowed_mentions'] == {'parse': []}
    assert len(patch['embeds']) == 1 and 'image' not in patch['embeds'][0]
    assert panel['legacy'](patch, kind, nonce) is None


def test_legacy_rejects_another_author_without_edit(tmp_path, monkeypatch):
    inspect = panel['inspect']
    monkeypatch.setitem(inspect.__globals__, 'STATE', tmp_path)
    pin = dict(App=1, Management=2, Log=3, Codex=4, Owner=5)
    monkeypatch.setitem(inspect.__globals__, 'read', lambda path: {
        'csharp-approved.json': pin, 'operations-panel.json': dict(channel=3, message=6, nonce='a' * 24),
        'codex-alerts.json': dict(Destination='2/4/5', Panel=dict(Message=7, Nonce='b' * 24))}[path.name])
    calls = []
    def request(route, data=None):
        calls.append((route, data))
        return dict(id='6', channel_id='3', author=dict(id='9', bot=True))
    monkeypatch.setitem(inspect.__globals__, 'request', request)
    with pytest.raises(ValueError):
        inspect('legacy')
    assert calls == [('3/messages/6', None)]


def test_old_proof_cannot_admit_cutover(tmp_path, monkeypatch):
    verify = host['verify_backup']
    for name in ('STATE', 'HEALTH'):
        monkeypatch.setitem(verify.__globals__, name, tmp_path)
    (tmp_path / 'preserving-backup-verification.json').write_text(json.dumps(
        dict(identity='first', verified=True, remote_restored=True, local_prior_preserved=True)))
    (tmp_path / 'summary.json').write_text(json.dumps(dict(status='success', data=1, verified=2)))
    for previous in ('first', 'different'):
        with pytest.raises(RuntimeError, match='restore_proof'):
            verify(previous)

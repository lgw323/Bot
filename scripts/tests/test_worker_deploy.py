"""Synthetic admission and reverse compatibility. No service credentials or network."""
import copy
import json
from pathlib import Path
import runpy
import pytest

@pytest.mark.parametrize('menu,banner', [('bot', 'online'), ('backup', 'vault')])
def test_hybrid_attachments_are_separate_and_bound_to_panel(menu, banner):
    names = [f'panel-{banner}-v1.png', f'{menu}-body-abc.png']
    parts = [dict(type=12, items=[dict(media=dict(url=f'https://cdn.discordapp.com/attachments/3/{i}/{n}'))])
             for i, n in enumerate(names, 1)]
    parts.append(dict(type=1, components=[dict(custom_id='ops:v2:service', options=[dict(value=menu, default=True)])]))
    card = dict(channel_id='3', attachments=[], components=[dict(type=17, components=parts)])
    assert panel['images'](card) == dict(zip(names, ['1', '2']))
    parts[0]['items'].extend(parts.pop(1)['items'])
    with pytest.raises(ValueError):
        panel['images'](card)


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


def test_embedded_attachments_survive_discord_omission():
    files = {'panel-online-v1.png': '11', 'trend-abc.png': '12'}
    embeds = [dict(image=dict(url=f'https://cdn.discordapp.com/attachments/3/{i}/{n}?ex=test'))
              for n, i in files.items()]
    item = dict(channel_id='3', attachments=[], embeds=embeds)
    assert panel['images'](item) == files
    with pytest.raises(ValueError):
        panel['images'](item | dict(channel_id='4'))
    with pytest.raises(ValueError):
        panel['images'](item | dict(attachments=[dict(filename='trend-abc.png', id='13')]))
    listed = [dict(filename=n, id=i) for n, i in files.items()]
    assert panel['images'](item | dict(attachments=listed, embeds=[
        dict(image=dict(url='attachment://' + n)) for n in files])) == files


def test_readback_recognizes_current_cards_and_detects_reupload(monkeypatch):
    inspect = panel['inspect']
    source = inspect.__globals__
    monkeypatch.setitem(source, 'read', lambda path: {
        'csharp-approved.json': dict(App=1, Management=2, Log=3, Codex=4, Owner=5),
        'operations-panel.json': dict(channel=3, message=6, nonce='a' * 24),
        'codex-alerts.json': dict(Destination='2/4/5', Panel=dict(Message=7, Nonce='b' * 24))}[path.name])
    monkeypatch.setitem(source, 'time', type('Clock', (), {'sleep': lambda _: None}))
    calls = []
    reupload = False

    v2 = False
    retired = []
    def request(route, *, retire=False):
        calls.append(route)
        log = route.startswith('3/')
        channel, mid, nonce, kind = ('3', '6', 'a', 'Log') if log else ('4', '7', 'b', 'Codex')
        ident = len(calls) if reupload else 8
        base = 'https://cdn.discordapp.com/attachments/' + channel + '/'
        item = dict(channel_id=channel, id=mid, author=dict(id='1', bot=True), attachments=[],
                    edited_timestamp=str(len(calls)), embeds=[
                        dict(image=dict(url=base + str(ident) + '/panel-online-v1.png')),
                        dict(title=panel['TITLES'][kind], footer=dict(text='KST · 패널: ' + nonce * 24),
                             image=dict(url=base + '9/trend-abc.png'))],
                    components=[dict(components=[dict(custom_id='ops:v2:refresh')])] if log else [])
        if v2:
            parts = [dict(type=12, items=[dict(media=e['image'])]) for e in item['embeds']]
            parts.append(dict(type=10, content='-# ' + panel['TITLES'][kind] + ' · KST · 패널: ' + nonce * 24))
            if log:
                parts.append(dict(type=9, accessory=dict(type=2, custom_id='ops:v2:refresh')))
                buttons = [dict(type=3, custom_id='ops:v2:service',
                                options=[dict(value=k, default=k == 'bot') for k in ['bot', 'backup', 'update', 'manual']])]
            else:
                buttons = [dict(type=2, style=5, url=url) for url in
                           ['https://chatgpt.com/codex/settings/usage', 'https://codex-reset.com/']]
            parts.append(dict(type=1, components=buttons))
            item.update(flags=32768, embeds=[], components=[dict(type=17, components=parts)])
        if retire:
            retired.append(route)
            return
        return [item] if '?' in route else item

    monkeypatch.setitem(source, 'request', request)
    inspect('before')
    v2 = True
    inspect('after')
    assert calls.count('3/messages/6') == 3 and calls.count('4/messages/7') == 2
    inspect('retire')
    assert retired == ['3/messages/6', '4/messages/7']
    wrong = request('3/messages/6')
    check = panel['check_panel']
    for change in (dict(flags=0), dict(content='other'), dict(components=[])):
        with pytest.raises(ValueError):
            check(wrong | change, 'Log', 'a' * 24)
    with pytest.raises(ValueError):
        check(wrong, 'Log', 'b' * 24)
    with pytest.raises(ValueError):
        check(wrong, 'Codex', 'a' * 24)
    reupload = True
    with pytest.raises(ValueError):
        inspect('after')


def test_previous_incident_work_list_and_cycle():
    cid, work, cycle = (key * 32 for key in 'abc')
    row = dict(CorrelationId=cid, CycleId=cycle)
    text = ('조치\n```text\n[DiscordBot Incident]\n상태\n[Identifiers]\nCorrelation ID\n' +
            cid + '\nWork ID · 시도 순\n' + work + '\n재생 주기 ID\n' + cycle + '\n```')
    msg = dict(embeds=[dict(description=text, footer=dict(text='DiscordBot · 사건 기록'))],
               components=[dict(components=[dict(custom_id='panel:latest')])])
    convert = panel['previous_ids']
    assert convert(msg, row | dict(CorrelationId=work)) is None
    assert convert(msg, row | dict(CycleId=work)) is None
    patch = convert(msg, row)
    assert patch['allowed_mentions']['parse'] == []
    assert patch['embeds'][0]['fields'] == [dict(name='식별자', value=(
        'Correlation ID\n`' + cid + '`\nWork ID · 시도 순\n`' + work + '`\n재생 주기 ID\n`' + cycle + '`'))]
    assert convert(msg | patch, row) is None


def test_submenu_has_its_own_banner_and_no_trend():
    url = 'https://cdn.discordapp.com/attachments/3/11/panel-vault-v1.png'
    card = dict(channel_id='3', attachments=[], embeds=[dict(image=dict(url=url)), {}],
                components=[dict(components=[dict(custom_id='ops:v2:service',
                                                   options=[dict(value='backup', default=True)])])])
    assert panel['images'](card) == {'panel-vault-v1.png': '11'}
    card['embeds'][1]['image'] = dict(url=url)
    with pytest.raises(ValueError):
        panel['images'](card)
    card['embeds'][1] = {}
    card['embeds'][0]['image']['url'] = url.replace('vault', 'module')
    with pytest.raises(ValueError):
        panel['images'](card)


def test_codex_readback_is_independent_of_poll_and_panel():
    fingerprints = panel['codex_fingerprints']
    case = dict(Keys=['one'], History=[dict(Receipt='token', Message=42)], NextHours=6, Current=dict(Deadline='date'))
    state = dict(Cases=[case])
    history, schedule = fingerprints(state)
    assert (history, schedule) == fingerprints(dict(state, NextPoll=1, Panel=dict(Message=2)))
    case['NextHours'] = 1
    assert fingerprints(state)[0] == history and fingerprints(state)[1] != schedule
    case['History'].clear()
    assert fingerprints(state)[0] != history

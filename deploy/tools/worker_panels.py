"""Read back approved Discord panels. Legacy mode only edits matching receipts while Bot is stopped."""
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import sys
import time

STATE = Path('/var/lib/discordbot/state')
TITLES = {'Log': 'Discord Bot · 운영 상태', 'Codex': 'CODEX ┃ 사용량 혜택 감시'}


def require(ok):
    if not ok:
        raise ValueError('panel evidence')


def read(path):
    require(path.resolve(strict=True) == path and path.stat().st_size <= 4194304)
    return json.loads(path.read_bytes())


def controls(message):
    return [c.get('custom_id') for row in message['components'] for c in row['components'] if c.get('custom_id')]


def previous_ids(message, row):
    """Restore the 8b7842c ID field only on an owned, editable incident during reversal."""
    body = message['embeds'][-1]
    nonce = row['CorrelationId'].replace('-', '')
    require(re.fullmatch('[a-f0-9]{32}', nonce))
    if (body.get('footer', {}).get('text') != 'DiscordBot · 사건 기록'
            or controls(message) != ['panel:latest'] or body.get('fields')):
        return None
    text = body.get('description', '')
    if '\n```text\n[DiscordBot Incident]\n' not in text or text.count('`') != 6:
        return None
    cycle = (row.get('CycleId') or '').replace('-', '')
    if cycle:
        require(re.fullmatch('[a-f0-9]{32}', cycle))
    match = re.search(r'\n\[Identifiers\]\nCorrelation ID\n' + nonce +
                      r'(?:\nWork ID · 시도 순((?:\n[a-f0-9]{32})+))?' +
                      ('\n재생 주기 ID\n' + cycle if cycle else '') + r'\n```\Z', text)
    if not match:
        return None
    ids = 'Correlation ID\n`' + nonce + '`'
    work = (match[1] or '').split()
    if len(work) > 24:
        # The old parser imports only the first ten. The complete block stays in the description.
        work = work[:10] + work[-14:]
    if work:
        ids += '\nWork ID · 시도 순' + ''.join('\n`' + key + '`' for key in work)
    if cycle:
        ids += '\n재생 주기 ID\n`' + cycle + '`'
    require(len(ids) <= 1024)
    embeds = [{k: e[k] for k in ('title', 'description', 'color', 'footer', 'image') if k in e}
              for e in message['embeds']]
    embeds[-1]['fields'] = [dict(name='식별자', value=ids)]
    return dict(embeds=embeds, allowed_mentions={'parse': []})


def restore_ids(pin):
    path = STATE / 'admin-incidents.json'
    if not path.exists():
        return
    journal = read(path)
    require(journal['App'] == pin['App'] and journal['Channel'] == pin['Log'] and journal['Version'] == 1)
    channel = str(pin['Log'])
    def owned(m):
        return (m['channel_id'] == channel and m['author']['id'] == str(pin['App']) and
                m['author'].get('bot') and not m.get('webhook_id') and len(m['embeds']) in (1, 2))
    recent = None
    for row in journal['Rows']:
        item = row['Item']
        # Terminal states cannot be edited again, except failed backup awaiting a verified restore.
        if not row['Pending'] and (item['State'] in (2, 6) or
                item['State'] == 0 and not item['Code'].startswith('backup_')):
            continue
        mid = row['Message']
        if row['Searching']:
            if recent is None:
                recent = request(channel + '/messages?limit=100')
            hits = [m for m in recent if owned(m) and previous_ids(m, item)]
            if len(hits) != 1:
                continue
            mid = int(hits[0]['id'])
        if not mid:
            continue
        require(type(mid) is int and mid > 0)
        route = f'{channel}/messages/{mid}'
        message = request(route)
        require(owned(message) and message['id'] == str(mid))
        patch = previous_ids(message, item)
        if patch:
            result = request(route, patch)
            require(owned(result) and result['id'] == str(mid) and
                    result['embeds'][-1]['fields'][0]['value'] == patch['embeds'][-1]['fields'][0]['value'])


def legacy(message, kind, nonce):
    """Keep the verified generation. No POST, no new receipt, no user-supplied fields."""
    body = message['embeds'][-1]
    rows = message['components']
    ids = controls(message)
    footer = body.get('footer', {}).get('text', '')
    if kind == 'Incident':
        require(re.fullmatch('[0-9a-f]{32}', nonce))
        if footer == 'Correlation ID ' + nonce and 'detail:' + nonce in ids:
            return None
        require(footer == 'DiscordBot · 사건 기록' and 'panel:latest' in ids and
                any(f['value'].startswith('Correlation ID\n`' + nonce + '`') for f in body['fields']))
        rows = [dict(type=1, components=[dict(type=2, style=2, label='상세 보기', custom_id='detail:' + nonce),
                                        dict(type=2, style=2, label='최신 제어판', custom_id='panel:latest')])]
        body = dict(body, footer={'text': 'Correlation ID ' + nonce})
    else:
        require(body['title'] == TITLES[kind] and re.fullmatch('[0-9a-f]{24}', nonce))
        if kind == 'Codex' and ids == ['codex:history:' + nonce] and len(message['embeds']) == 1:
            return None
        require(footer.endswith(' · 패널: ' + nonce))
        if kind == 'Codex':
            require(not ids and len(rows) == 1 and 2 <= len(rows[0]['components']) <= 3)
            rows[0]['components'].append(dict(type=2, style=2, label='상세 기록', custom_id='codex:history:' + nonce))
        else:
            require('ops:v2:refresh' in ids and 'ops:v2:service' in ids)
            if len(ids) == 5 and len(message['embeds']) == 1:
                return None
            require(len(ids) == 2 and len(rows) == 2)
            for name, label in [('restart', '재시작'), ('update', '업데이트'), ('backup', '백업')]:
                rows[1]['components'].append(dict(type=2, style=2, disabled=True, label=label + ' · 비활성',
                                                  custom_id='ops:v2:' + name))
    return dict(embeds=[{k: body[k] for k in ('title', 'description', 'fields', 'color', 'footer') if k in body}],
                components=rows, attachments=[], allowed_mentions={'parse': []})


def request(route, data=None, *, retire=False):
    token = (Path(os.environ['CREDENTIALS_DIRECTORY']) / 'discord_token').read_text().strip()
    conn = http.client.HTTPSConnection('discord.com', timeout=8)
    try:
        conn.request('DELETE' if retire else 'GET' if data is None else 'PATCH', '/api/v10/channels/' + route,
                     None if data is None else json.dumps(data).encode(),
                     {'Authorization': 'Bot ' + token, 'Content-Type': 'application/json',
                      'User-Agent': 'DiscordBot (https://github.com/lgw323/Bot, 1.0)'})
        response = conn.getresponse()
        if retire:
            require(response.status == 204)
            return
        require(response.status == 200)
        raw = response.read(4194305)
        require(len(raw) <= 4194304)
        return json.loads(raw)
    finally:
        conn.close()


def container(item):
    parts = item.get('components', [])
    return parts[0]['components'] if len(parts) == 1 and parts[0].get('type') == 17 else []


def panel_marker(item, kind):
    prefix = '-# ' + TITLES[kind] + ' · '
    return [c['content'] for c in container(item) if c.get('type') == 10 and c['content'].startswith(prefix)]


def check_panel(item, kind, nonce):
    require(item.get('flags', 0) & 32768 and not item.get('embeds') and not item.get('content'))
    markers = panel_marker(item, kind)
    require(len(markers) == 1 and re.fullmatch('[a-f0-9]{24}', nonce)
            and markers[0].endswith(' · 패널: ' + nonce))
    parts = container(item)
    rows = [part['components'] for part in parts if part['type'] == 1]
    accessories = [part['accessory'] for part in parts if part['type'] == 9]
    require(len(rows) == 1)
    if kind == 'Log':
        require(len(rows[0]) == 1 and rows[0][0].get('custom_id') == 'ops:v2:service'
                and [o['value'] for o in rows[0][0]['options']] == ['bot', 'backup', 'update', 'manual']
                and sum(bool(o.get('default')) for o in rows[0][0]['options']) == 1
                and len(accessories) == 1 and accessories[0].get('custom_id') == 'ops:v2:refresh')
    else:
        require(not accessories and len(rows[0]) in (2, 3) and all(b['style'] == 5 for b in rows[0])
                and {b['url'].rstrip('/') for b in rows[0]} >=
                {'https://chatgpt.com/codex/settings/usage', 'https://codex-reset.com'})


def submenu(item):
    keys = [o['value'] for row in container(item) or item.get('components', []) for c in row.get('components', [])
            if c.get('custom_id') == 'ops:v2:service' for o in c.get('options', []) if o.get('default')]
    return {'backup': 'vault', 'update': 'module', 'manual': 'console'}.get(keys[0]) if len(keys) == 1 else None


def images(item):
    # Discord may remove embedded files from attachments while keeping their signed CDN URLs.
    files = {f['filename']: f['id'] for f in item['attachments']}
    require(len(files) == len(item['attachments']))
    channel = item['channel_id']
    menu = submenu(item)
    prefixes = ('panel-' + menu + '-',) if menu else ('panel-', 'trend-')
    if container(item):
        media = [i['media'] for part in container(item) if part['type'] == 12 for i in part['items']]
        if menu == 'vault' and len(media) == 2:
            prefixes = ('panel-vault-', 'backup-body-')
        elif menu is None and any(c.get('custom_id') == 'ops:v2:service' for row in container(item)
                                  for c in row.get('components', [])) and len(media) == 2 and 'bot-body-' in media[1]['url'].split('?')[0]:
            prefixes = ('panel-', 'bot-body-')
        if prefixes[-1] in ('backup-body-', 'bot-body-'):
            require([len(p['items']) for p in container(item) if p['type'] == 12] == [1, 1])
        require(len(media) == len(prefixes))
    else:
        require(len(item['embeds']) == 2 and (not menu or not item['embeds'][1].get('image')))
        media = [e['image'] for e in item['embeds'] if e.get('image')]
        require(len(media) == len(prefixes))
    for image, prefix in zip(media, prefixes):
        url = image['url'].split('?')[0]
        match = re.fullmatch(r'https://(?:cdn\.discordapp\.com|media\.discordapp\.net)/attachments/'
                             + re.escape(channel) + r'/([1-9][0-9]*)/(' + prefix + r'[A-Za-z0-9_-]+\.png)', url)
        if match:
            ident, filename = match.groups()
            require(files.setdefault(filename, ident) == ident)
        else:
            require(url.startswith('attachment://' + prefix) and url.removeprefix('attachment://') in files)
    require(len(files) == len(set(files.values())) == len(prefixes))
    return files


def codex_fingerprints(codex):
    # Compare only delivery records and outstanding reminders, never export their contents.
    cases = codex['Cases']
    history = [(c['Keys'][0], c['History']) for c in cases if c['History']]
    schedule = [(c['Keys'][0], c['NextHours'], c['Current']['Deadline']) for c in cases if c['NextHours']]
    return tuple(hashlib.sha256(json.dumps(sorted(rows, key=lambda row: row[0]), sort_keys=True).encode()).hexdigest()
                 for rows in (history, schedule))


def inspect(mode):
    pin = read(Path('/etc/discordbot/csharp-approved.json'))
    if mode == 'previous':
        return restore_ids(pin)
    log = read(STATE / 'operations-panel.json')
    codex = read(STATE / 'codex/codex-alerts.json')
    require(log['channel'] == pin['Log'] and codex['Destination'] == f"{pin['Management']}/{pin['Codex']}/{pin['Owner']}")
    entries = [('Log', log['message'], log['nonce']), ('Codex', codex['Panel']['Message'], codex['Panel']['Nonce'])]
    if mode == 'legacy' and (STATE / 'admin-incidents.json').exists():
        incidents = read(STATE / 'admin-incidents.json')
        require(incidents['App'] == pin['App'] and incidents['Channel'] == pin['Log'])
        entries.extend(('Incident', row['Message'], row['Item']['CorrelationId'].replace('-', ''))
                       for row in incidents['Rows'] if row['Message'] and row['Pending'])
    for kind, mid, nonce in entries:
        channel = pin['Log' if kind == 'Incident' else kind]
        require(type(channel) is int and type(mid) is int and mid > 0)
        route = f'{channel}/messages/{mid}'
        def fetch():
            item = request(route)
            require(item['id'] == str(mid) and item['channel_id'] == str(channel)
                    and item['author']['id'] == str(pin['App']) and item['author']['bot'] and not item.get('webhook_id'))
            return item
        item = fetch()
        if mode == 'legacy':
            patch = legacy(item, kind, nonce)
            if patch:
                request(route, patch)
                require(legacy(fetch(), kind, nonce) is None)
            continue
        if container(item):
            check_panel(item, kind, nonce)
            if mode == 'retire':
                # V2 cannot be cleared. The previous Worker replaces these two known missing receipts.
                require(kind != 'Log' or not log.get('previous'))
                request(route, retire=True)
                continue
        else:
            require(mode in ('before', 'retire'))
            body = item['embeds'][-1]
            require(body['title'] == TITLES[kind])
            if mode == 'before' and len(item['embeds']) == 1:
                if kind == 'Log' and submenu(item):
                    require(body['footer']['text'].endswith(' · 패널: ' + nonce)
                            and controls(item) == ['ops:v2:service', 'ops:v2:refresh'])
                else:
                    require(legacy(item, kind, nonce) is None)
                continue
            require(body['footer']['text'].endswith(' · 패널: ' + nonce) and len(item['embeds']) == 2)
            require('ops:v2:refresh' in controls(item) if kind == 'Log' else not controls(item))
            if mode == 'retire':
                continue
        files = images(item)
        page = request(f'{channel}/messages?limit=100')
        require(not any(m['author']['id'] == str(pin['App']) and m['id'] != str(mid)
                        and (panel_marker(m, kind) or any(e.get('title') == TITLES[kind] for e in m.get('embeds', [])))
                        for m in page))
        if kind == 'Log' and mode == 'after':
            # One interval may cross a graph refresh. A changed ID for the same file is never valid.
            for _ in range(2):
                time.sleep(36)
                again = fetch()
                check_panel(again, kind, nonce)
                updated = images(again)
                require(all(updated[name] == files[name] for name in files.keys() & updated.keys()))
                shared = files.keys() & updated.keys()
                changed_body = any(name.startswith(('bot-body-', 'backup-body-')) for name in updated)
                if (updated == files or (changed_body and shared)) and again.get('edited_timestamp') != item.get('edited_timestamp'):
                    break
                files, item = updated, again
            else:
                raise ValueError('no stable edit')
    return codex


if __name__ == '__main__':
    require(os.geteuid() != 0 and sys.argv[1:] in (['before'], ['after'], ['legacy'], ['previous'], ['retire']))
    try:
        state = inspect(sys.argv[1])
        if sys.argv[1] in ('before', 'after'):
            print(*codex_fingerprints(state))
    except Exception as error:
        import traceback
        frames = traceback.extract_tb(error.__traceback__)
        line = next(frame.lineno for frame in reversed(frames) if frame.filename == __file__ and frame.name != 'require')
        print(f'panel_check_{line}', flush=True)
        sys.exit(1)

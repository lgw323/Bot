"""Read back approved Discord panels. Legacy mode only edits matching receipts while Bot is stopped."""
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


def request(route, data=None):
    token = (Path(os.environ['CREDENTIALS_DIRECTORY']) / 'discord_token').read_text().strip()
    conn = http.client.HTTPSConnection('discord.com', timeout=8)
    try:
        conn.request('GET' if data is None else 'PATCH', '/api/v10/channels/' + route,
                     None if data is None else json.dumps(data).encode(),
                     {'Authorization': 'Bot ' + token, 'Content-Type': 'application/json',
                      'User-Agent': 'DiscordBot (https://github.com/lgw323/Bot, 1.0)'})
        response = conn.getresponse()
        require(response.status == 200)
        raw = response.read(4194305)
        require(len(raw) <= 4194304)
        return json.loads(raw)
    finally:
        conn.close()


def images(item):
    # Discord may remove embedded files from attachments while keeping their signed CDN URLs.
    files = {f['filename']: f['id'] for f in item['attachments']}
    require(len(item['embeds']) == 2 and len(files) == len(item['attachments']))
    channel = item['channel_id']
    for embed, prefix in zip(item['embeds'], ('panel-', 'trend-')):
        image = embed['image']
        url = image['url'].split('?')[0]
        match = re.fullmatch(r'https://(?:cdn\.discordapp\.com|media\.discordapp\.net)/attachments/'
                             + re.escape(channel) + r'/([1-9][0-9]*)/(' + prefix + r'[A-Za-z0-9_-]+\.png)', url)
        if match:
            ident, filename = match.groups()
            require(files.setdefault(filename, ident) == ident)
        else:
            require(url.startswith('attachment://' + prefix) and url.removeprefix('attachment://') in files)
    require(len(files) == len(set(files.values())) == 2)
    return files


def inspect(mode):
    pin = read(Path('/etc/discordbot/csharp-approved.json'))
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
        body = item['embeds'][-1]
        require(body['title'] == TITLES[kind])
        if mode == 'before' and len(item['embeds']) == 1:
            require(legacy(item, kind, nonce) is None)
            continue
        require(body['footer']['text'].endswith(' · 패널: ' + nonce) and len(item['embeds']) == 2)
        require('ops:v2:refresh' in controls(item) if kind == 'Log' else not controls(item))
        files = images(item)
        page = request(f'{channel}/messages?limit=100')
        require(not any(m['author']['id'] == str(pin['App']) and m['id'] != str(mid)
                        and any(e.get('title') == TITLES[kind] for e in m['embeds']) for m in page))
        if kind == 'Log' and mode == 'after':
            # One interval may cross a graph refresh. A changed ID for the same file is never valid.
            for _ in range(2):
                time.sleep(36)
                again = fetch()
                updated = images(again)
                require(all(updated[name] == files[name] for name in files.keys() & updated.keys()))
                if updated == files and again.get('edited_timestamp') != item.get('edited_timestamp'):
                    break
                files, item = updated, again
            else:
                raise ValueError('no stable edit')


if __name__ == '__main__':
    require(os.geteuid() != 0 and sys.argv[1:] in (['before'], ['after'], ['legacy']))
    try:
        inspect(sys.argv[1])
    except Exception as error:
        import traceback
        frames = traceback.extract_tb(error.__traceback__)
        line = next(frame.lineno for frame in reversed(frames) if frame.filename == __file__ and frame.name != 'require')
        print(f'panel_check_{line}', flush=True)
        sys.exit(1)

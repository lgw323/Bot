# Watch real Chrome verification

This is an **opt-in, networked browser investigation**, separate from the offline
`pytest tests/` suite. It uses an already installed Chrome and Playwright; it does
not install packages or change application dependencies. No production config,
DB, credentials, invite or browser profile is used. The fixture binds only to
127.0.0.1:8765, uses a temporary synthetic SQLite DB, and serves the real Watch app.
The media is the public example from the official YouTube IFrame API reference.

1. Set `PYTHON_DOTENV_DISABLED=1` and `PYTHONDONTWRITEBYTECODE=1`. Run
   `python tests/browser/watch_fixture.py` with the existing development Python.
2. Make the existing Playwright package available through `NODE_PATH` if needed.
   Set `WATCH_CHROME` to the installed Chrome executable, `WATCH_TCP_FAULT=1`,
   `WATCH_STRICT_AUTOPLAY=1`, and `WATCH_BROWSER_RESULT` to an ignored scratch JSON.
   Run `node tests/browser/watch_real_chrome.cjs`.
3. POST to the fixture-only `http://127.0.0.1:8765/fixture/shutdown` to stop cleanly
   and remove the temporary synthetic DB. Never expose this fixture server.

For a pre/post warm-cache regression, serve the exact old HTML with
`--template <offline-exported-player.html>`, and set `WATCH_REFRESH_ONLY=1` for the
browser runner. This creates an already-playing room using the real iframe API
and real WebSocket, then reloads the same room. It isolates reload startup from
initial-selection bugs. Repeat with the current template. The old template must
FAIL with snapshot present / iframe absent before claiming that the startup race
is reproduced. The all-feature run uses the ordinary playlist selection UI.

The real-browser runner preserves HTTP caching (no Playwright response routing),
records only hashes, safe event categories/revisions/booleans/positions, and keeps
all capabilities, video identifiers/URLs, names and raw payloads out of evidence.
Read-only CDP probes use `userGesture=false`: ordinary automation evaluation can
otherwise enable autoplay and accidentally hide the blocked-client case.
`X-Watch-Client-Revision` is the SHA256 of the served UTF-8 template before the
per-response CSP nonce substitution; normalized HTML and inline JS hashes are
also recorded. Compare this header with the exact candidate asset, not just the
server pin. Headers must remain `no-store` without an ETag. The page registers no
service worker. A production browser/cache/Cloudflare identity check still needs
the actual public response; localhost evidence does not substitute for it.

Two independent browser contexts are valid independent participants: the server
creates a unique peer per WebSocket. This runner verifies two distinct server
peers, play/pause/seek propagation, an actually blocked client's inability to
overwrite authority, explicit recovery, and no duplicate after reconnect.
For the final user check, normal Chrome plus Incognito/another isolated profile
can therefore replace waiting for a friend. Count actual server clients too.

Chrome 153's DevTools Offline did **not** interrupt an established WebSocket in
the observed environment. Do not call that a reconnect PASS. The optional local
TCP proxy cuts the second context's real socket while the first keeps the room
alive; it observes clients 2→1→2, playing/paused hydration and terminal closure.
It is restricted to the local fixture and necessary public YouTube TLS tunnels,
does not decrypt TLS, and is not a production proxy. A future approved public-path
check needs an equivalent single-context TCP interruption through an audited
public-host TLS relay, or a real network interruption of one device while another
stays connected. Do not disconnect every client beyond the existing 5-second
empty-room grace and call the resulting expiry a reconnect defect.

Never run auxiliary Python polling processes on Pi while production live
validation is active. Read the existing observer's safe output with cat/SCP;
do not broaden the writer guard. This fixture is local-only and must be stopped
before final cross-platform candidate verification.

## Watch 장거리 탐색 검증

기존 가상환경, 고정 SDK와 로컬 NuGet 캐시, 설치된 Chrome이 필요하다. `tests/browser/Watch-Diagnostic.cmd`를 실행하면 임시 빌드와 합성 DB로 C# 방을 열고, 같은 새 Chrome 프로필에서 비교용 공식 IFrame으로 이동한다. 계정 로그인 없이 창을 앞에 두고 기다린다. 공개 예제만 음소거로 실행하며 포트 39851~39853과 임시 루프백 포트 하나를 사용한다. 결과는 실행기 옆 `diagnostics/results-*/watch-diagnostic.json`에 쓴다. 생성된 결과는 저장소에 추가하지 않는다.

각 이벤트는 시작 후 경과 밀리초, 분류, 숫자 순서다. `pass`는 목표에 맞는 재생 위치가 연속 3회 진행된 경우, `check`는 제한 시간 내 미확인이다. `finish` 값은 0이 완료, 1이 플레이어 또는 방 준비 지연, 2가 재생 시작 지연, 3이 측정 중 예외다. 0도 모든 시험의 성공을 뜻하지 않는다. 창을 중간에 닫으면 측정이 일부만 남을 수 있다.

아래 명령은 저장소 루트에서 실행한다. 두 번째 명령은 별도 대조군으로만 Chrome에 자동화 표시를 추가한다. 기본 실행기는 이 인자를 사용하지 않는다.

```powershell
$env:RELAY_DOTNET = "$HOME\Desktop\my_project\my_money\.tools\dotnet\dotnet.exe"
.venv\Scripts\python.exe -B tests/browser/watch_diagnostic.py --output "$env:TEMP\watch-comparison" --automation-control
```

개발용 네트워크·버퍼 표본은 기존 Playwright와 설치된 Chrome에서만 수집한다. `LAB_OUTPUT`은 새 폴더로 지정한다. 공개 영상은 `LAB_CLIP` 값 api, bunny, song 중에서만 선택한다. `LAB_VISIBLE=1`은 창이 보이는 자동화이고 일반 실행기와는 다르다. 최소 플레이어의 음소거 비교에는 `LAB_MUTED=1`, 새 연결에서 특정 지점만 확인할 때는 `LAB_FIRST=75s`, `1142s`, `25%`, `50%`, `75%`, `95%` 또는 `rapid`를 사용한다. `stage=complete`와 각 `rows[].pass`를 함께 검사한다. 요청 주소와 본문, 콘솔 원문을 저장하지 않는다.

```powershell
$env:LAB_OUTPUT = (New-Item -ItemType Directory -Path (Join-Path $env:TEMP ([guid]::NewGuid()))).FullName
$env:LAB_CLIP = 'api'
$env:LAB_MODE = 'source'
node tests/browser/watch_media.cjs
$env:LAB_MODE = 'minimal'
node tests/browser/watch_media.cjs
$env:LAB_MODE = 'python'
.venv\Scripts\python.exe -B tests/browser/watch_lab.py --python --browser tests/browser/watch_media.cjs
$env:LAB_MODE = 'relay'
.venv\Scripts\python.exe -B tests/browser/watch_lab.py --browser tests/browser/watch_media.cjs
```

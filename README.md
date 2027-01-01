# DiscordBot

친구들이 음성 채널에서 음악을 듣고 영상을 함께 보며 대화하는 Discord 서비스다. 대화와 음성 참여 기록, 생일 카드, 서버별 설정과 비공개 운영 알림을 함께 제공한다. **소스와 실제 배포 버전은 다를 수 있다.** [운영 스냅샷](docs/operations.md#worker-운영-스냅샷)에서 확인 시각·실행판·복귀 하한을 읽고 [실제 상태](docs/operations.md#실행-확인)를 다시 조회한다.

## 사용하기

봇을 멘션하고 help를 입력하면 사용법을 볼 수 있다. 음악 채널의 /재생에서 곡을 검색한 뒤 음성 채널에서 신청한다. /시청으로 공동 시청 링크를 만든다. /내정보, /랭킹, /생일목록에서 활동과 생일을 확인한다. /생일등록과 /생일삭제는 관리자용이다. Worker에서 새 서버는 봇 소유자의 승인 후 /설정에서 채널과 기능을 켠다. 자세한 공개 범위와 조작은 [제품 명세](docs/product-spec.md)에 있다.

## 소스와 문서

정식 관리 원본은 Desktop/my_project/DiscordBot 한 곳이다. [GitHub main](https://github.com/lgw323/Bot)과 비교하고 로컬 경로나 운영 자격을 빌드에 넣지 않는다.

| 위치 | 책임 |
|---|---|
| [bot](bot/) | .NET Worker, Discord.Net, SQLite, SkiaSharp, 전용 음성 처리와 [xUnit](bot/tests/DiscordBot.Tests/) |
| [watch-server](watch-server/README.md) | 독립 ASP.NET Core 서버, 내장 브라우저 템플릿과 공동 시청 검증 |
| [src/discordbot](src/discordbot/) | Python 구성·제어·미디어·저장·운영 어댑터와 이전 실행 경로 |
| [compatibility/v1](compatibility/v1/) | 최초 DB 작성기와 복호화 호환성의 고정 비교 원본. manifest.json 지문과 LF를 유지한다. |
| [deploy](deploy/) | systemd·고정 도구·[승인 배포 및 복귀](deploy/runbooks/approved-operators.md)·[Watch 독립 전환](deploy/runbooks/watch-independent.md) |
| [tests](tests/) · [scripts](scripts/) | 합성 회귀, 브라우저·소스 검증, 배포 도구 시험 |

개발자는 [작업 지침](AGENTS.md), [기능과 설계 의도](docs/product-spec.md), [Pi 운영과 복구](docs/operations.md), [주요 변경](CHANGELOG.md)을 작업 범위에 맞게 읽는다.

## Windows에서 준비하고 검증하기

Python 3.12, Git, PowerShell 7.4 이상, FFmpeg와 각 global.json에 맞는 SDK를 사용한다. bot과 watch-server에서 SDK 11.0.101 호환 패치를 선택한다. 대상 런타임은 .NET 10이다. Worker의 정확한 런타임·직접 참조는 [프로젝트](bot/src/DiscordBot.Worker/DiscordBot.Worker.csproj), 전이 의존성은 [잠금 파일](bot/src/DiscordBot.Worker/packages.lock.json)을 따른다. 설치가 승인된 새 환경에서만 아래 준비 명령을 실행한다.

```powershell
python -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements-dev.txt
```

Discord.Net 3.20.2의 WebSocket과 Dave는 [libdave 1.3.0 전용 음성 호환 수정](bot/voice_sdk.py)을 적용한 고정 소스에서 빌드한다. 처음 한 번 아래와 같이 원본을 준비한다. 이미 내려받은 원본이 있으면 Verify.ps1의 -VoiceSource에 해당 저장소 경로를 넘겨도 된다. 개별 dotnet 명령을 사용할 때는 먼저 `python -IB bot/voice_sdk.py`를 실행한다. 생성된 SDK 소스는 .artifacts 아래에 두며 커밋하지 않는다.

```powershell
git clone --branch 3.20.2 --depth 1 https://github.com/discord-net/Discord.Net.git bot/.artifacts/Discord.Net
```

루트에서 실행한다. $Dave는 검토된 Windows x64 libdave v1.3.0 DLL의 절대 경로다. [검증기](bot/Verify.ps1)가 Opus와 DAVE 지문을 확인한다. 비밀이나 운영 DB 없이 실행하는 로컬 진입점은 --self-test다. 공개 원본에는 운영 자격과 시험 앱의 개인 식별값을 넣지 않는다. 별도 시험 앱의 결합 모드를 다시 빌드할 때만 보존한 비공개 Trial.html 원본을 MSBuild의 TrialPage 속성으로 지정한다. 일반 빌드·운영 게시에는 포함하지 않는다.

```powershell
$py = (Resolve-Path .venv/Scripts/python.exe).Path
$Dave = (Resolve-Path bot/.artifacts/input/bin/libdave.dll).Path
& $py -B -m pytest tests/ scripts/tests/
& $py -IB deploy/tools/build_operator_assets.py --with-watch --with-worker
./bot/Verify.ps1 -ReferenceRoot $PWD -Python $py -Opus .venv/Lib/site-packages/discord/bin/libopus-0.x64.dll -Dave $Dave
dotnet bot/src/DiscordBot.Worker/bin/Release/net10.0/DiscordBot.Worker.dll --self-test
```

검증기는 잠금 복원, 패키지 감사, Release 빌드·형식 검사, 자체 검사·xUnit과 linux-arm64 게시·ELF·심볼 검사를 실행한다. ARM64 운영에는 검증된 Linux 네이티브 라이브러리가 추가로 필요하다. Watch 로컬 실행은 [Watch 안내](watch-server/README.md)를 따른다.

### 운영 연결 없는 점검

기존 시험 봇을 재사용할 때는 [Windows 비공개 시험 봇](docs/operations.md#windows-비공개-시험-봇)에서 시작한다. 기본 사전 점검은 `pwsh -NoProfile -File bot/tests/Invoke-PrivateTrial.ps1`이다. 실제 시험과 미회수 자산 복구는 각각 별도 승인이 필요하다.

고정 이력 검사가 있으므로 전체 Git 이력을 사용한다. 시험용 입력은 정식 원본 안의 Git 제외 경로에만 놓는다. 과거 버전은 Git에서 조회하고 시험용 사본은 종료 시 제거한다. 운영 백업과 검증한 복귀판은 별도로 보호한다.

- `& $py -B tests/browser/watch_diagnostic.py --preflight`로 Watch 의존성과 빌드를 확인한다.
- Windows에서 Worker와 Watch의 잠금 복원을 마친 뒤 `./bot/tests/Verify-Trial.ps1`로 합성 DB·오디오·WebSocket을 검사한다. 비공개 `bot/.artifacts/trial/Trial.html`, 위 두 DLL과 지문이 맞는 libsodium이 필요하다. 선택한 캐시 경로는 복원 때와 같게 맞춘다. 화면 시험은 `-Browser`로 시작하고 루프백 주소가 표시되면 Playwright가 준비된 다른 터미널에서 `node bot/tests/phase10-browser.cjs`를 실행한다. 기존 설치를 재사용할 때는 그 터미널의 `NODE_PATH`에 Playwright가 있는 `node_modules`를, `TRIAL_CHROMIUM`에 사용할 Chromium 실행 파일을 지정할 수 있다. 시험이 끝나면 화면에서 종료를 요청한다.
- 비공개 복구 도구의 검토된 파일만 `bot/.artifacts/recovery-tools/`에 둔다. `& $py -IB bot/verify_stopped_state.py`는 판독기 지문을 확인하고 합성 상태를 암호화해 로컬 Git에서 다시 읽는다. 공통 표준의 전송 시험을 추가로 실행할 때만 인수로 해당 표준 경로를 준다.
- Linux 일반 사용자로 `python3 -IB bot/verify_v2_order.py`와 `python3 -IB bot/verify_worker_release.py`를 실행한다. 후자는 Worker ARM64 게시물(`bot/.artifacts/arm`)과 독립 Watch 게시물(`dotnet publish watch-server -c Release -r linux-arm64 --self-contained true -p:UseAppHost=true -o bot/.artifacts/watch10-arm`)을 사용한다. 이전 Watch 시험물이 없으면 임시 사본의 매니페스트에 공백을 추가해 전환과 복귀를 검증한다. 실제 복귀판으로 사용하지 않는다. Linux ARM64용 libdave 입력은 `bot/.artifacts/input/lib/libdave.so`에 분리한다.

상태 변환과 단일 인증 도구는 `python -B -m pytest bot/test_project_status.py scripts/tests/test_worker_deploy.py`로 확인한다. 실제 승격과 복귀는 [Worker 운영 절차](deploy/runbooks/approved-operators.md#current-c-worker-on-independent-watch)를 따른다.

Python 시험은 conftest.py에서 환경 상속과 .env 읽기를 제한한다. 실제 DB나 실서비스에 연결하지 않는다. Linux 종료 시험은 비운영 systemd에서만 A2_LINUX_PROCESS_TESTS=1로 선택한다. [격리 실행기](scripts/run_guarded_tests.py)와 [정지 WAL 모형](deploy/tools/stopped_wal.py)은 합성 자료용이다. 실제 배포 시에는 [운영 절차](docs/operations.md)의 설치본 검사도 필요하다.

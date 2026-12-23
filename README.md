# DiscordBot

친구들이 음성 채널에서 음악을 듣고 영상을 함께 보며 대화하는 Discord 서비스다. 대화와 음성 참여 기록, 생일 카드, 서버별 설정과 비공개 운영 알림을 함께 제공한다. **소스와 실제 배포 버전은 다를 수 있다.** [운영 현황](docs/operations.md)에서 실행 언어와 활성 범위를 확인한다.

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

Python 3.12, Git, PowerShell 7.4 이상, FFmpeg와 각 global.json에 맞는 SDK를 사용한다. 대상 런타임은 .NET 10이다. 설치가 승인된 새 환경에서만 아래 준비 명령을 실행한다.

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
& $py -B -m pytest tests/ scripts/tests/
& $py -IB deploy/tools/build_operator_assets.py --with-watch --with-worker
./bot/Verify.ps1 -ReferenceRoot $PWD -Python $py -Opus .venv/Lib/site-packages/discord/bin/libopus-0.x64.dll -Dave $Dave
dotnet bot/src/DiscordBot.Worker/bin/Release/net10.0/DiscordBot.Worker.dll --self-test
```

검증기는 잠금 복원, 패키지 감사, Release 빌드·형식 검사, 자체 검사·xUnit과 linux-arm64 게시·ELF·심볼 검사를 실행한다. ARM64 운영에는 검증된 Linux 네이티브 라이브러리가 추가로 필요하다. Watch 로컬 실행은 [Watch 안내](watch-server/README.md)를 따른다.

상태 변환과 단일 인증 도구는 `python -B -m pytest bot/test_project_status.py scripts/tests/test_worker_deploy.py`로 확인한다. 실제 승격과 복귀는 [Worker 운영 절차](deploy/runbooks/approved-operators.md#current-c-worker-on-independent-watch)를 따른다.

Python 시험은 conftest.py에서 환경 상속과 .env 읽기를 제한한다. 실제 DB나 실서비스에 연결하지 않는다. Linux 종료 시험은 비운영 systemd에서만 A2_LINUX_PROCESS_TESTS=1로 선택한다. [격리 실행기](scripts/run_guarded_tests.py)와 [정지 WAL 모형](deploy/tools/stopped_wal.py)은 합성 자료용이다. 실제 배포 시에는 [운영 절차](docs/operations.md)의 설치본 검사도 필요하다.

# WATCH RELAY · 독립 서버

같은 저장소의 ASP.NET Core 10 실행 파일로 Watch HTTP와 WebSocket만 분리한다. 2026-12-16부터 Raspberry Pi 5에서 ARM64 독립 릴리스로 운영한다. Python Discord Bot이 서명된 루프백 제어로 방과 초대를 관리한다. Bot의 승인 번들에 Watch 실행 파일을 포함하지 않는다. 개인 서비스 표준 0.2.0-rc.1, 운영 개정 3과 디자인 개정 1을 이 프로젝트 범위에서 적용한다.

## 로컬 실행

저장소 루트에서 기존 Python 가상환경과 .NET 10 SDK를 사용한다. Windows의 격리된 미리보기는 결과 폴더의 `Watch-Relay.cmd`로도 실행할 수 있다.

```powershell
Push-Location watch-server
dotnet restore --locked-mode
dotnet build -c Release --no-restore
dotnet format --verify-no-changes --no-restore --severity warn
Pop-Location
.venv\Scripts\python.exe -B tests/browser/watch_lab.py --preview
```

실험용 SQLite와 키를 매번 새로 만들고 127.0.0.1의 39721~39723 포트만 사용한다. 열린 주소를 같은 PC의 다른 브라우저에 복사해 함께 시청한다. 외부에는 공유하지 않는다. YouTube 재생에는 인터넷과 브라우저의 재생 허용이 필요하다. 마지막 창을 닫고 유예 시간이 지나거나 콘솔에서 Ctrl+C로 종료하면 실험 방을 정리한다.

- [브라우저 검증 도구](../tests/browser/README.md)의 `Watch-Diagnostic.cmd`는 기존 Chrome의 임시 프로필에서 음소거한 합성 방과 공식 IFrame을 순서대로 연다. 진단 결과 중 숫자와 허용된 이벤트만 담은 `watch-diagnostic.json`만 공유한다. 자동화 Chrome은 같은 영상도 버퍼 밖 탐색이 실패할 수 있다.
- 인수 없이 실행하면 실제 Python 제어 클라이언트와 3개 소켓을 사용한 계약 시험이다. `--python`으로 같은 템플릿을 Python 서버에서 비교한다.
- `--browser tests/browser/watch_matrix.cjs`는 설치된 Chrome과 Node의 playwright가 필요하며 실제 YouTube에 접속한다. 빈 `LAB_OUTPUT` 디렉터리를 지정하면 화면과 measure.json을 기록한다. CHECK 항목은 재생 실패로 집계한다. 스크립트의 정상 종료만으로 통과 판정하지 않는다.
- Pi의 별도 임시 디렉터리에서 `dotnet publish -c Release -r linux-arm64 --self-contained true -p:UseAppHost=true` 결과와 Python 시험 환경을 사용한다. `--binary /절대경로/WatchRelay --bench --recovery`는 합성 DB에서만 복원, 중복 기동 거부와 Python 복귀를 시험한다. 경합 시험에 기본 포트 외 39731~39733도 비워 둔다. 운영 파일과 환경을 연결하지 않는다.

## 유지할 계약

Discord의 명령, 초대 발급과 공개·관리 메시지, 최고관리자 종료 권한은 Python이 맡는다. 초대 소지자는 공동 조작할 수 있고 별도 로그인이나 방장 권한은 없다. 방 8개, 방당 8명, 6시간 만료, 개설 유예 30초와 빈 방 5초, 대기열 100개가 기준이다. 채팅은 실시간 전달이며 수신 확인은 읽음 보증이 아니다.

`/watch`, `/api/playlist/{session}`과 add/remove, `/ws/{session}` 및 서명된 `/internal/watch/{operation}` 계약을 유지한다. 신규 클라이언트는 `?relay=2`로만 forVideo 검사와 media_ack, chat_ack를 사용한다. 기존 클라이언트에는 두 메시지를 추가하지 않는다. 서버가 단조 시계와 revision으로 방 순서를 정하며 소켓을 바꾸면 해당 연결의 순서만 다시 시작한다. 공유 템플릿은 빌드 때 포함된다. HTML만 교체해서는 C# 서버가 바뀌지 않는다.

서버는 브라우저가 실제 재생하는지 확정할 수 없다. 프레임의 영상 ID·상태·위치를 함께 확인한다. 버퍼링 자체를 일시정지로 보내지 않는다. 광고나 브라우저의 자동재생 제한을 우회하지 않는다. [공식 IFrame Player API](https://developers.google.com/youtube/iframe_api_reference#seekTo)에 따라 확정 탐색에만 `seekTo(t, true)`를 사용한다. 250ms 간격으로 관찰하며 버퍼링 중에는 자동으로 영상을 다시 로드하지 않는다. 원격 탐색 위치에 도달한 뒤 진행과 오차를 함께 확인한다. 재생이 진행되지만 오차가 남으면 한 번 추가 보정한다. 5초 이상 정체되면 본인 화면에 재시도를 표시한다. 직접 재시도할 때만 같은 영상을 방의 최신 위치로 다시 연다. 정지 상태로 준비된 영상은 재생을 강제하지 않는다.

## 배포 전 확인과 복귀

[Watch 전용 배포·복귀 절차](../deploy/runbooks/watch-independent.md)를 따른다. 전용 경로가 없는 운영판은 공동 배포를 유지한다. 최초 운영 Python에는 차단 API가 없다. 지정한 릴리스와 쓰기 코드 지문이 일치할 때만 전용 bootstrap에서 빈 방·목록·초대 확인과 쓰기 임대 반납을 같은 트랜잭션에서 수행한다. 로컬 Python 진입판과 C#은 동일한 서명 경로에서 `drain_status`로 차단 여부를 확인하고 `drain`의 `enabled`로 개설을 차단하거나 재개한다. 전환 중 기동은 `WATCH_DRAIN=1`을 사용한다. 기존 방은 계속 동작하며 방과 목록, Discord 정리 대기가 모두 비어야 전환한다.

Discord는 5초 주기로 종료된 초대를 조회하고 공개 및 관리 메시지를 정리한 뒤 확인을 보낸다. SQLite의 방과 목록에는 소켓이나 재생 시계가 없다. 그 행만으로 세션을 복구하지 않는다. C# 기본 기동은 잔여 데이터를 보존하며 거부하고, 전용 실행기는 Python 복귀 전에도 잔여 데이터와 소유권을 검사한다. 별도 승인된 장애 복구에서만 종료 처리하고 Discord 정리 대상을 보존한다.

1. **승인 전에는 실서비스에 연결하지 않는다.** 기존 Python Watch 시작 시 소유권 확보 과정에서 이전 방과 목록을 정리한다. 별도 포트여도 같은 DB를 향한 예비 기동은 금지한다. C#은 기존 DB의 적용 이력 및 체크섬을 ledger.txt와 비교한다. 스키마를 만들거나 변경하지 않는다. 유효한 소유권이 있거나 미정리 방·목록·미종료 의도가 있으면 기동을 거부한다.
2. ARM64 바이너리와 내장 화면 지문, 승인한 Bot 버전, 복원할 직전 Watch 버전을 한 배포 기록에 묶는다. 기존 공동 경로는 두 릴리스의 일치를 요구한다. 독립 모드는 Watch 실행 경로와 상태 응답을 별도 영수증에 대조한다. 같은 버전 문자열을 임의로 지정해 검사를 통과시키지 않는다. 전환 전에는 공동 배포기에서 별도로 실행하지 않는다.
3. 별도 제한 계정에서 서비스 관리자와 기존 보호 설정을 사용한다. WATCH_DB는 기존 DB 절대 경로, WATCH_BACKUP_MARKER는 기존 latest.json의 읽기 전용 경로다. 파일이 없으면 백업 나이를 -1로 표시한다. WATCH_ORIGIN은 경로 없는 기존 HTTPS 원점이다. WATCH_RELEASE는 실제 배포 식별자다. WATCH_PUBLIC_PORT, WATCH_CONTROL_PORT, WATCH_HEALTH_PORT는 기존 수신 포트에 맞추며 셋 모두 루프백 전용이다. WATCH_CONTROL_KEY와 WATCH_CAPABILITY_KEY는 기존 비밀 공급원에서만 주입한다. 코드, 명령 인수, 로그에 키나 초대 주소를 기록하지 않는다. DNS·터널·Discord 권한은 그대로 둔다.
4. 서비스 전환 창에는 새 방 생성 경로가 닫혔는지 확인한다. 기존 방이 한 개라도 남아 있으면 연기한다. 정상 종료와 초대 정리 확인 후 현행 백업 및 격리 복원 성공을 확인한다. 로컬 24쌍, 원격 최신 90쌍과 30일 대표의 합집합을 유지하는 기존 작업을 그대로 사용한다. 운영 DB에 시험 복원을 하지 않는다.
5. 전환기가 기존 Watch만 정지하고 프로세스·포트·소유권 반환을 확인한다. 후보 기동 후 비공개 live/ready의 service와 release, 서명 cleanup, metrics, 공개 ready와 Bot PID를 확인한다. 확정 후 신규 개설 차단이 해제되면 외부 초대 흐름을 확인한다. 10초 소유권을 매초 갱신한다. 경합 시 준비 상태를 내리고 복구 후 서명 응답으로 진단을 보낸다. 소유권을 잃은 프로세스는 갱신하지 않는다.
6. 장애 시 신규 방 개설만 차단한다. 방이 남아 있으면 정상 종료와 초대 정리를 기다린다. 전환기가 공실과 소유권을 재확인한 뒤 Watch를 중지하도록 한다. 메모리 속 재생 상태와 기존 초대는 인계되지 않는다. 비정상 종료 후 잔여 행은 자동 정리하지 않는다. 소유자 부재와 백업을 확인하고 별도 승인 후에만 WATCH_RECOVER_STALE=1을 한 번 사용한다. 기본 설정에 남기지 않는다. 첫 전환에서는 고정한 Bot 릴리스의 검증된 Python Watch로 복귀한다. 이후에는 직전 정상 Watch 압축본의 지문과 의존성을 확인하고 복귀한다. DB를 과거본으로 덮어쓰지 않는다. 정상 확인 후 설치본 하나와 직전 압축본 최대 하나만 유지한다.

**운영 확인 범위**　공개 주소에서 합성 초대로 참여, 재접속, 채팅, 대기열, 종료와 링크 만료를 확인했다. 실제 Discord 메시지 발급과 휴대폰 시청은 별도 확인 대상이다. 종료 후 복구가 실패하면 미완료 영수증을 보존하고 원인을 확인한다. [종료 후 확인](../deploy/runbooks/watch-independent.md#장애와-수동-복구)을 따른다. `LAB_WS_DELAY=150`은 WebSocket 각 방향에 150ms 지연을 넣어 3인 교차 탐색과 복귀까지 검사한다. 실제 휴대폰과 다른 회선의 재생은 별도로 재확인한다. Pi 합성 부하는 `tests/browser/watch_load.py --binary <WatchRelay>`와 `--python`으로 비교한다. ARM64의 단계별 컴파일을 끈 설정은 초기 CPU와 RSS를 줄이는 대신 최초 준비가 느려질 수 있다.

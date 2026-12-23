# WATCH RELAY · 독립 서버

같은 저장소의 ASP.NET Core 10 실행 파일로 Watch HTTP와 WebSocket만 분리한다. 2026-12-16부터 Raspberry Pi 5에서 ARM64 독립 릴리스로 운영한다. Discord Bot이 서명된 루프백 제어로 방과 초대를 관리한다. Bot의 승인 번들에 Watch 실행 파일을 포함하지 않는다. 개인 서비스 표준 0.2.0-rc.1, 운영 개정 4와 디자인 개정 1을 이 프로젝트 범위에서 적용한다.

## Windows 진단 사전 점검

저장소 루트에서 `tests\browser\Watch-Diagnostic.cmd --preflight`를 실행한다. 실행기 위치에서 `.venv`와 소스를 찾고 `%ProgramFiles%\dotnet\dotnet.exe`로 `watch-server/global.json`의 SDK 11.0.101 호환 패치를 선택한다. 실행 대상은 .NET 10이다. Chrome 설치, Python 의존성, 로컬 NuGet 캐시로 잠금 복원과 임시 Release 빌드, .NET·ASP.NET Core 런타임을 확인한다. 방·포트·브라우저를 열거나 외부 영상을 재생하지 않는다.

인수 없이 실행하면 실제 Chrome·YouTube 비교를 시작한다. 기존 `--check`도 동일한 외부 진단을 실행하며 종료 대기만 생략한다. 외부 연결이 승인된 경우에만 사용한다.

## 로컬 실행

저장소 루트에서 기존 Python 가상환경과 global.json에 고정한 SDK를 사용한다. 명령은 저장소 루트에서 시작한다.

```powershell
Push-Location watch-server
dotnet restore --locked-mode
dotnet build -c Release --no-restore
dotnet format --verify-no-changes --no-restore --severity warn
Pop-Location
.venv\Scripts\python.exe -B tests/browser/watch_lab.py --preview
```

실험용 SQLite와 키를 매번 새로 만들고 127.0.0.1의 39721~39723 포트만 사용한다. 열린 주소를 같은 PC의 다른 브라우저에 복사해 함께 시청한다. 외부에는 공유하지 않는다. YouTube 재생에는 인터넷과 브라우저의 재생 허용이 필요하다. 마지막 창을 닫고 유예 시간이 지나거나 콘솔에서 Ctrl+C로 종료하면 실험 방을 정리한다.

- [브라우저 검증 도구](../tests/browser/)의 진단 실행기는 기존 Chrome의 임시 프로필에서 음소거한 합성 방과 공식 IFrame을 순서대로 연다. 진단 결과 중 숫자와 허용된 이벤트만 담은 `watch-diagnostic.json`만 공유한다. 자동화 Chrome은 같은 영상도 버퍼 밖 탐색이 실패할 수 있다.
- 인수 없이 실행하면 실제 Python 제어 클라이언트와 3개 소켓을 사용한 계약 시험이다. `--python`으로 같은 템플릿을 Python 서버에서 비교한다.
- `--browser tests/browser/watch_matrix.cjs`는 설치된 Chrome과 Node의 playwright가 필요하며 실제 YouTube에 접속한다. 빈 `LAB_OUTPUT` 디렉터리를 지정하면 화면과 measure.json을 기록한다. CHECK 항목은 재생 실패로 집계한다. 스크립트의 정상 종료만으로 통과 판정하지 않는다.
- Pi의 별도 임시 디렉터리에서 `dotnet publish -c Release -r linux-arm64 --self-contained true -p:UseAppHost=true` 결과와 Python 시험 환경을 사용한다. `--binary /절대경로/WatchRelay --bench --recovery`는 합성 DB에서만 복원, 중복 기동 거부와 Python 복귀를 시험한다. 경합 시험에 기본 포트 외 39731~39733도 비워 둔다. 운영 파일과 환경을 연결하지 않는다.

## 유지할 계약

Discord의 명령, 초대 발급과 공개·관리 메시지, 최고관리자 종료 권한은 Discord Bot이 맡는다. 초대 소지자는 공동 조작할 수 있고 별도 로그인이나 방장 권한은 없다. 서버당 방 4개, 전체 8개, 방당 8명, 6시간 만료, 개설 유예 30초와 빈 방 5초, 대기열 100개가 기준이다. 채팅은 실시간 전달이며 수신 확인은 읽음 보증이 아니다.

`/watch`, `/api/playlist/{session}`과 add/remove, `/ws/{session}` 및 서명된 `/internal/watch/{operation}` 계약을 유지한다. 신규 클라이언트는 `?relay=2`로만 forVideo 검사와 media_ack, chat_ack를 사용한다. 기존 클라이언트에는 두 메시지를 추가하지 않는다. 서버가 단조 시계와 revision으로 방 순서를 정하며 소켓을 바꾸면 해당 연결의 순서만 다시 시작한다. 공유 템플릿은 빌드 때 포함된다. HTML만 교체해서는 C# 서버가 바뀌지 않는다.

서버는 브라우저가 실제 재생하는지 확정할 수 없다. 프레임의 영상 ID·상태·위치를 함께 확인한다. 버퍼링 자체를 일시정지로 보내지 않는다. 광고나 브라우저의 자동재생 제한을 우회하지 않는다. [공식 IFrame Player API](https://developers.google.com/youtube/iframe_api_reference#seekTo)에 따라 확정 탐색에만 `seekTo(t, true)`를 사용한다. 250ms 간격으로 관찰하며 버퍼링 중에는 자동으로 영상을 다시 로드하지 않는다. 원격 탐색 위치에 도달한 뒤 진행과 오차를 함께 확인한다. 재생이 진행되지만 오차가 남으면 한 번 추가 보정한다. 5초 이상 정체되면 본인 화면에 재시도를 표시한다. 직접 재시도할 때만 같은 영상을 방의 최신 위치로 다시 연다. 정지 상태로 준비된 영상은 재생을 강제하지 않는다.

## 브라우저와 복구 검증

기본 계약 시험과 외부 YouTube 시험은 구분한다. 승인된 외부 검증에서만 Chrome 임시 프로필, 기존 Playwright와 합성 DB를 사용한다. 루트에서 LAB_OUTPUT을 빈 폴더로 지정하고 `python -B tests/browser/watch_lab.py --browser tests/browser/watch_media.cjs`로 장거리 탐색·교체·개인 복구를 확인한다. LAB_WS_DELAY=150은 각 방향에 150ms 지연을 넣는다. 상태·영상 ID·재생 위치와 오차, 만료·재접속·초대 정리를 함께 확인한다. 자동화의 버퍼링과 실제 기기 결과를 구분한다.

[독립 운영과 복귀](../deploy/runbooks/watch-independent.md)를 따른다. SQLite의 방과 목록에는 소켓과 재생 시계가 없다. 남은 행만으로 방을 복원하지 않는다. 서버는 ledger.txt의 적용 이력과 체크섬을 확인하며 DB를 생성하거나 마이그레이션하지 않는다. 기존 소유권과 미정리 상태가 있으면 기동을 거부한다. Discord가 종료 초대를 조회해 공개·관리 메시지를 정리하고 확인을 보낸다. 비정상 종료 시에는 소유자 부재와 백업 확인, 별도 복구 승인 후에만 WATCH_RECOVER_STALE을 일회성으로 사용한다. 운영 DB를 향해 예비 인스턴스를 기동하지 않는다.

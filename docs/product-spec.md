# 제품 의도와 유지 계약

## C# Worker 전환 계약

- 기존 7개 명령에 `/설정`을 추가한다. 소유자가 서버를 승인하고 해당 서버 관리자 또는 서버 소유자가 공지·음악·선택 생일 채널과 기능을 지정한다. 공지·생일 채널은 음악 채널과 분리한다. 설정은 즉시 저장하며 5분 뒤 메뉴를 다시 연다. 승인 해제 시 기록을 보존하고 작업을 멈춘다.
- `/재생` 또는 음악 채널의 단독 YouTube 주소로 신청한다. 음량·음소거·대기열·반복·추천은 서버별이며 내 보관함은 사용자 공용이다. 같은 음성방에서 조작하고 입퇴장 안내는 새 서버에서 기본으로 꺼져 있다.
- `/내정보`는 9단계·최고 110레벨, `/랭킹`은 서버 TOP 10이다. `/생일등록`, `/생일삭제`는 해당 서버 관리자와 소유자가 사용하며 `/생일목록`과 오전 9시 카드는 서버별이다. 개인 관리 서버에서는 기존 기록만 보존한다.
- `/시청` 초대는 링크 소지자가 사용한다. 독립 Relay는 서버당 최대 4방, 전체 8방을 허용한다. 관리 서버 강제 종료는 봇 소유자 전용이다. Watch 서비스 자체 관제는 웹 상태판에서 담당한다.
- Codex 예고·리마인더·관측·완료·취소의 상태와 발송 영수증을 보존한다. 지정된 소유자만 최초 멘션하고 편집에서는 멘션을 허용하지 않는다. 과거 이벤트 일괄 발송을 금지한다.

## 현재 소스 경계 (2026-10-18)

현재 제품 구현은 `src/discordbot/`의 V2입니다. 루트 V1 시작·Cog·DB 파일은
로컬 정리 대상에서 제거됐고, 실제 DB·Engagement·Music 비교 코드는
[`compatibility/v1`](../compatibility/v1/README.md)에 출처와 해시를 기록해 보존합니다.
이 분리는 아래 동작·데이터 호환성 계약을 변경하지 않습니다. 과거 V1 경로를
언급한 기록은 배경 설명이며 현행 실행 지침은 운영 문서와 V2 runbook입니다.

이 문서는 DiscordBot을 왜 운영하는지, 사용자가 각 기능에서 무엇을 기대하는지와
명시적인 승인 없이 바꾸면 안 되는 계약을 정의하는 제품 기준 문서입니다.
실행과 테스트 명령은 루트 `README.md`, Raspberry Pi 운영 절차는
`operations.md`, 코딩 에이전트의 작업 방식은 루트 `AGENTS.md`에서 관리합니다.

## 1. 프로젝트 목적과 운영 범위

- 친구들과 게임할 때 사용할 음악 봇에서 시작했습니다.
- 현재 친구 서버 1개와 개인 관리·로그 서버 1개에서 사용합니다.
- 실제 봇은 Raspberry Pi에서 실행하며, Pi에서 코드를 직접 편집하지 않습니다.
- 당장은 소규모 운영이지만 향후 다른 서버로 확장될 가능성은 남겨 둡니다.

## 2. 기능별 사용자 의도와 유지 동작

### 음악

- 목적은 친구들이 게임하거나 대화할 때 음악 전용 채널을 공동 주크박스처럼
  사용하는 것입니다.
- 음악 전용 채널은 대화방이 아니라 주크박스처럼 사용합니다.
- 즐겨찾기는 Discord 사용자 기준이며, 어느 서버에서든 같은 목록을 사용합니다.
- 재시작 직전의 음성 채널, 재생 위치, 현재 곡, 대기열, 반복 모드와 자동 재생
  설정을 복원하는 것이 목표 동작입니다.
- 대기열, 일시정지·재개, 건너뛰기, 셔플, 한 곡·전체 반복과 자동 재생을
  유지합니다. 공동 조작은 실행 직전에 봇과 같은 음성 채널에 있는 사람 또는 지정 관리자에게 허용합니다.
  개인 저장과 목록 조회는 기존대로 이용할 수 있습니다.
- 검색·탐색만으로 연결하거나 이동하지 않습니다. 신청 확정 시 현재 음성 채널을 확인합니다.
  다른 채널로 이동하려면 기존 채널에 사람이 없고 준비·재생·일시정지·재시도·대기 중인 곡이
  없어야 합니다. 지정 관리자에게도 같은 이동 기준을 적용합니다.
- 전용 채널에서는 지원하는 YouTube 링크 한 개만 올리면 곡 또는 재생목록을 신청합니다.
  설명, 다른 링크 또는 첨부가 함께 있으면 공유 메시지로 남깁니다.
- 추천 재생을 켜면 마지막 곡의 정상 종료 또는 건너뛰기 뒤에 다음 곡을 찾습니다.
  수동 대기열과 반복 재생으로 남은 곡이 우선입니다. 링크를 조회 중이면 결과를 기다리고,
  직접 신청한 곡이 추가되면 대기 중인 추천을 폐기합니다.
  제목에 드러난 분위기 단서를 우선하고 최근 같은 아티스트의 반복을 줄입니다. 유사도 수치나 없는 메타데이터를 만들지 않습니다.
- 기준 곡의 YouTube 믹스에서 최대 20곡을 받아 제목의 장르·분위기 단서와 최근 신청 취향으로
  우선순위를 정합니다. 단서가 부족하면 믹스 순서와 업로더를 참고합니다. 음원 자체를 분석하지
  않습니다. 건너뛴 경우 같은 요청자가 최근 끝까지 들은 신청곡이 있으면 그 곡을 기준으로 삼습니다.
- 믹스를 불러오지 못하거나 후보가 없으면 장르·분위기, 업로더, 제목 등으로 검색합니다.
  기존 조회 시간 한도 안에서 믹스를 포함해 최대 3회 시도하고, 적합한 곡이 없으면 대기합니다.
  90초 초과 600초 미만의 곡만 대상으로 하며, 최근 50곡의 동영상 ID와 정리한 곡명을 비교해
  중복을 거릅니다. 연속해서 같은 업로더가 나오면 다른 후보에 우선권을 줍니다.
- 중복 방지 기록과 취향은 서버별 메모리에만 유지하며 재시작 시 초기화합니다. 서버에서 최근
  끝까지 들은 직접 신청곡 20개 중 같은 요청자의 곡만 취향에 반영합니다. 개인 보관함은 조회하지 않습니다.
- 한 곡 이상 대기열에 반영되면 공개 패널 갱신을 최대 3초 기다린 뒤 해당 요청의
  단독 링크 메시지만 삭제합니다. 꺾쇠로 감싼 링크도 포함합니다. 문구나 첨부가
  있거나 고정된 메시지, 실패하거나 결과가 없는 요청의 원문은 보존합니다.
  안내는 임시 공개 메시지 한 건으로 보냅니다. 패널 갱신 지연이나 원문 삭제 실패로
  이미 추가한 곡을 다시 요청하지 않습니다.
- 음악 대시보드를 갱신하는 동안 기존 버튼 입력을 계속 처리하며, 갱신 성공 후 최신 상태의
  버튼으로 전환합니다. 전송 실패만으로 기존 버튼의 callback 연결을 끊지 않습니다.
- 공개 패널은 현재 곡·아티스트·표지, 경과·전체 시간, 다음 두 곡과 대기열 수를 보여줍니다.
  길이를 모르는 곡에는 경과 시간을 표시합니다. 반복·추천 재생과 재생 제어는 버튼으로,
  서버 인기곡은 최대 세 곡의 선택 메뉴로 조작합니다. 음량 버튼에서 현재 곡과 다음 재생에
  적용할 음량을 퍼센트로 입력합니다. 입력과 결과 안내는 요청자에게만 표시합니다.
- 곡 변경·일시정지·재개는 이벤트로 반영하고, 시간만 흐를 때는 약 20초마다 진행률을
  갱신합니다. 재시작 복원을 위한 재생 위치는 별도로 약 10초마다 확인합니다.
- 재생 중이거나 대기곡이 있을 때 수동 퇴장은 재생 상태와 제거될 대기곡 수를 먼저 보여줍니다. 30초 안에 요청자가 확인하면 음성 채널과 권한, 세션과 대기열 등을 실행 직전에 다시 검사합니다. 자동 퇴장과 재연결에는 적용하지 않습니다.
- 개인 보관함은 이번 실행에서 확인한 저장 순서를 최신순으로 표시합니다. 사용자와 곡을 구분해 최근 4,096건을 메모리에 보관합니다. 저장 시각이 없는 항목과 재시작 후의 기록은 기존 주소순입니다. SQLite 행 번호를 저장 시각으로 해석하지 않습니다.
  현재 페이지 선택과 전체 선택을 구분합니다. 한 번에 최대 50곡을 추가하거나 삭제할 수 있습니다. 삭제 모드에서는 수량을 확인하고 목록이 달라지면 이전 확인을 거부합니다. 대기열과 보관함은 독립적입니다.
- 검색 결과·보관함·대기열 관리는 요청자에게만 열립니다. 메뉴에 현재 페이지의 첫 세 곡을
  미리 보여주며, 25곡 단위로 이동합니다. 서버와 사용자·만료 시간을 검사하고, 확인 도중
  대기열이 변경되면 이전 목록의 전체 삭제를 거절합니다.
- 재시작 시 지정 채널의 핀과 기록에서 봇이 작성한 음악 패널을 식별하고 같은 메시지를 갱신합니다.
  중복 정리는 같은 봇의 고정되지 않은 음악 패널만 대상으로 합니다. 이전 V2 릴리스로 돌아갈 때
  같은 패널을 재사용하고, 더 오래된 Embed 형식으로 돌아갈 때는 새 메시지에 인계합니다.
- 봇·사용자 입장 시 기존 gTTS 안내를 순서대로 재생합니다. 음악이 재생 중이면 곡의 시간이
  계속 흐릅니다. 안내 준비 후 250ms 동안 음악을 설정 음량의 25%로 낮춥니다. 안내 종료 후
  100ms 유지하고 400ms 동안 최신 설정으로 복귀합니다. 일시정지한 곡은 진행하지 않으며
  음소거는 안내에도 적용합니다. 곡 종료·건너뛰기·연결 해제 시 해당 곡의 안내를 정리합니다.
- 일시적인 음악 스트림 실패는 첫 실패 뒤 3초, 두 번째 실패 뒤 8초를 기다려
  해당 곡을 새로 준비해 재시도합니다. 세 번째 실패 때만 현재 곡을 건너뛰며,
  재연결 대기 중에도 사용자가 건너뛰기를 누르면 즉시 다음 곡으로 이동합니다.
- 기본 재생 엔진은 계정 cookie 없이 `web_embedded` client로 오디오를 제한된 임시
  cache에 완전히 받은 뒤 FFmpeg가 로컬 파일을 재생합니다. 영상 소유자가 embedding을
  막은 경우에는 `android_vr` client로 한 번 폴백합니다. 두 client는 현재 GVS
  PO Token이 필요 없는 경로이며 IPv4를 강제합니다.
- 다운로드 중 건너뛰기는 실행 중인 yt-dlp process를 취소합니다. 완성 파일만
  재사용하고 부분 파일은 제거하며, 재생·decode 실패가 나면 해당 곡 cache를 버리고
  3초·8초 재시도에서 새로 받습니다.
- `MUSIC_PLAYBACK_BACKEND=direct`는 운영 rollback용으로 기존의 임시 URL 직접 재생을
  유지합니다. 이 경로의 mweb 추출에는 곡별 PO Token을 사용하지만, 일부 스트림이
  FFmpeg의 열린 HTTP Range 요청을 403으로 거부할 수 있습니다.

### 종료된 대화 요약

2026-12-10에 대화 요약을 종료했습니다. 명령 동기화 후에는 `/요약`이 사라지고,
요약을 위한 채널 기록 조회·대화 수집·Gemini 전송도 종료됩니다. 기존 Discord 요약 메시지는
채널에 남으며 버튼 지원은 종료됩니다. 생일 알림은 계속 서버별 메인 채널로 보냅니다.

### 경험치와 랭킹

- @봇 help는 일반 명령 5개와 관리자 명령 2개, 음악 채널 신청·조작 조건과 응답 범위를 안내합니다.
- /내정보는 개인 응답입니다. /랭킹은 기본 공개이며 개인 응답을 선택할 수 있습니다. 이름을 찾지 못하면 숫자 ID 대신 ‘알 수 없는 멤버’를 표시합니다.

- 채팅과 음성 채널 활동을 친구 서버의 가벼운 참여 기록으로 사용합니다.
- 음악 전용 텍스트 채널의 모든 메시지는 채팅 경험치에서 제외합니다. 음성 경험치와 누적 점수는 유지합니다.
- 기존 글자 길이 계산, 음성 체류 시간 환산, 레벨 요구 경험치 공식과
  `/내정보`, `/랭킹`의 데이터 의미를 유지합니다.
- 향후 다른 서버로 확장할 수 있도록 guild별 데이터 구조를 불필요하게
  단일 서버 전용으로 축소하지 않습니다.

### 생일

- 생일 알림은 친구들이 대화하는 메인 채널에서 사용합니다.
- 생일 알림은 현재 매일 오전 9시를 기준으로 동작합니다.
- 관리자 등록·삭제 권한을 유지합니다. `/생일목록`은 기본 공개이며 개인 열람을 선택할 수 있습니다.

### Watch Together

**사용자 확인 · 2026-12-16**　Discord 음성 대화와 함께 영상을 봅니다. 공동 재생, 대기열과 자체 채팅을 모두 유지합니다. WATCH RELAY 표식과 중계 장비 도면은 입장 및 복구 화면에서 강조하고, 시청 중에는 영상과 YouTube 조작부를 가리지 않습니다.

**로컬 구현 · 운영 전환 전**　데스크톱은 대기열만 펼치고 채팅은 독립적으로 여닫습니다. 휴대폰에서는 두 패널을 접고 필요한 하나를 엽니다. 접힌 채팅에 미확인 수를 표시합니다. 방 연결과 실제 재생을 구별합니다. 한 사람의 버퍼링은 그 사람의 화면에서만 복구하며 직접 조작은 함께 반영합니다. [독립 Watch 서버와 전환 조건](../watch-server/README.md)을 참고하세요.

- 버퍼링 자체는 공동 일시정지나 새 탐색 명령이 아닙니다. 원격 탐색은 영상 ID, 상태, 위치와 시간 진행을 확인합니다. 지연 중에는 자동으로 영상을 다시 불러오지 않습니다. 시간 초과·자동재생 차단·영상 오류를 구분해 해당 참여자에게 재시도를 제공합니다. 사용자 재시도는 방의 최신 위치를 기준으로 자기 화면만 복구합니다.
- Watch 전환 준비 중에는 서명된 내부 제어로 새 방 생성을 닫고 기존 방의 종료와 Discord 초대 정리 확인을 기다립니다. 방이 남아 있으면 배포를 연기합니다. 기존 방 수명과 퇴장 유예, 강제 종료와 정리 규칙을 유지합니다. 재시작한 서버에 이전 소켓과 재생 시계를 인계하지 않습니다.

- 목적은 친구들이 Discord 초대 링크를 공유해 별도 계정 없이 같은 YouTube
  영상을 가볍게 동시 시청하는 것입니다.
- 친구들이 초대 링크를 공유해 브라우저에서 입장하는 방식입니다.
- 별도 로그인이나 방장 권한은 현재 없습니다.
- Discord 초대는 개설 시각부터 첫 입장까지 35초(초기 30초와 빈 방 유예 5초)의 마감을 표시합니다. 링크를 가진 참여자는 재생과 대기열을 함께 조작합니다. 개설자는 방장이 아닙니다.
  방이 다시 비면 개설 30초 후와 마지막 퇴장 시각 중 늦은 쪽에서 5초를 더합니다. 개설 후 최대 수명은 6시간입니다. 기존 서버의 만료 시각과 서명 계약을 유지합니다.
- 유효한 방의 새로고침·재접속은 서버가 가진 영상·위치·재생 또는 일시정지 상태를 복원합니다.
  연결 표시만으로 재생 성공을 뜻하지 않습니다. 자동재생이 차단되거나 재생 상태를 확인하지 못하면
  `재생 이어가기`를 표시하며 사용자가 직접 눌러 현재 위치에서 이어갑니다.
- 공유 대기열에는 검증된 YouTube 영상 URL만 추가하며, 브라우저에 표시하는
  제목·추가자·채팅 입력은 HTML로 실행되지 않도록 처리합니다.
- 세션이 생성되면 개인 로그 채널에 최고관리자 전용 강제 종료 버튼이 나타납니다.
  버튼은 접속자를 끊고 초대 메시지, 세션과 공유 대기열을 함께 정리합니다.
- 봇 재시작 뒤 접속자가 없는 이전 세션은 한 번 정리합니다. 별도 로그인이나
  초대 링크 자체의 접근 제한은 아직 없습니다.
- 웹 화면은 어두운 전술 네트워크 콘솔과 주황색 상태 신호를 사용하는 Watch
  Relay 시각 언어를 따르되, 영상 감상과 접근성을 방해하지 않도록 효과를
  절제합니다.

### 관리자 로그

- 한 곡의 최초 준비부터 종료까지 재생 주기를 구분합니다. 같은 곡의 재신청과 반복은 새 주기로 처리합니다. 대기, 준비 완료와 재생 시작 신호를 구분하며 실제 청취 여부를 추정하지 않습니다.
- 음악 재생 실패는 관리자 채널의 같은 카드에 최신 상태를 기록합니다. 상세는 지정 관리자와 메시지를 매번 확인하고 개인 응답으로만 제공합니다. 진단 전달 실패로 음악을 다시 실행하지 않습니다.
- Discord 운영 패널에는 Bot의 검증된 실행 버전만 표시합니다. 정기 백업은 매일 04시 KST가 목표이며 운영 감시와 함께 전환합니다. 수동 요청함, 타이머 활성, 보호 차단, 작업 결과는 독립된 관측입니다. 예약 지연, 복원 가능 사본의 RPO 25시간, 배포 전 검증 사본 6시간 미만은 각각 근거가 있을 때만 표시합니다.

- 로컬 운영 로그와 개인 관리 Discord 서버를 오류 확인 창구로 사용합니다.
- 다른 라이브러리의 로그 handler를 임의로 제거하지 않고, Discord 재연결 때
  원격 handler를 중복 추가하지 않습니다.
- Watch Together 강제 종료 제어는 개인 관리 서버의 최고관리자만 사용할 수
  있어야 합니다.

## 3. 큰 구성요소와 책임

| 구성요소 | 책임 |
| --- | --- |
| `main_bot.py` | 환경 설정을 읽고 Discord 봇과 기능 모듈을 시작 |
| `database_manager.py` | SQLite 연결, 스키마, 기능별 데이터와 SQL 백업·복구 |
| `cogs/music/` | Discord 음악 요청, 실제 재생, 버튼 UI와 재시작 상태 |
| `cogs/leveling/`, `cogs/birthday/` | 활동 경험치와 생일 관리 |
| `cogs/watch_together/` | Discord 초대, HTTP·WebSocket 서버와 웹 화면 |
| `cogs/logging/` | 로컬·Discord 오류 로그와 관리자 제어 화면 |
| `scripts/` | Pi 코드 업데이트와 DB 백업 자동화 |

`main_bot.py`는 프로그램 시작만 담당하고 새로운 기능 처리는 각 `cogs/` 아래에
두는 방향을 유지합니다. DB 복구와 스키마 준비가 끝난 뒤 FastAPI와 Cog를
시작하여 외부 요청이나 기능 이벤트가 준비되지 않은 DB에 접근하지 않게 합니다.
DB 연결과 저장은 현재 `database_manager.py`에
집중되어 있으며, 향후 내부 분리 시에도 기존 공개 함수와 데이터 형식은 유지합니다.
DB 연결 설정은 봇 전용 연결 함수에서만 적용하며 Python 표준 `sqlite3.connect`를
전역으로 변경하지 않습니다. 시작 시 원격 백업 조회, SQL 복구와 스키마 준비는
서로 분리된 단계로 실행됩니다.

음악 재시작 상태는 `music_state_store.py`가 기존 JSON 형식 그대로 저장·로드하고,
`music_session_restorer.py`가 읽은 값을 Discord 채널과 재생 대기열에 적용합니다.
저장 중 오류가 나면 마지막 정상 상태 파일을 유지하며, 정상적으로 읽은 상태 파일은
기존과 같이 한 번만 사용한 뒤 삭제합니다.
종료 시 활성 음악 세션이 없다면 이전의 정상 스냅샷은 제거하지만, 손상된 JSON은
원인 확인을 위해 보존합니다.

## 4. 데이터와 백업의 현재 상태

현행 V2는 [배포·복구 절차](operations.md)와 [백업 순환 기준](../deploy/runbooks/approved-operators.md)을 따릅니다.
아래 V1 경로와 보존 수는 호환성 검토를 위한 과거 기록입니다. 현재 설치에 적용하지 않습니다.

### 초기 호환성 결정

V2의 PHASE 3에는
explicit bootstrap, fail-closed validation, SQLite compatibility repository와 copy-only migration/
restore가 구현됐습니다. 범위와 검증은
[V2 데이터 계약](rebuild/phases/phase-03/data-compatibility-contract.md)에 기록합니다.
기존 운영 파일과 사용자 기능은 이 추가만으로 전환되지 않습니다.

V2 PHASE 4의 XP/profile/ranking/birthday와 Discord adapter도 별도 구성으로 구현했습니다.
완료분 voice XP, calendar/Feb-29 정책과 중복 처리 경계는
[Engagement 계약](rebuild/phases/phase-04/engagement-contract.md)을 따릅니다. 이 추가는 V1 운영
봇의 동작이나 실제 DB를 변경하지 않습니다.

### 저장소 분리

- 공개 코드 저장소는 [`lgw323/Bot`](https://github.com/lgw323/Bot)이며
  `main` 브랜치에 코드, 테스트와 문서만 둡니다.
- 운영 백업 저장소는 비공개 [`lgw323/Bot-Data`](https://github.com/lgw323/Bot-Data)이며
  코드 이력과 독립된 `db-backup` 브랜치에 최신 암호화 백업 한 개만 둡니다.
- 공개 코드 저장소에는 `db-backup` 브랜치를 만들지 않습니다.
- 실제 저장소 주소는 각 실행 환경의 `.env`에 있는 `DB_BACKUP_REMOTE_URL`로
  지정합니다. 이 값이 없으면 공개 `origin`으로 우회하지 않습니다.

### 운영 데이터

- SQLite DB: `data/bot_database.db`
- 재시작용 음악 상태: `data/music_state.json`
- SQL 백업: `data/database_backup.sql`
- Pi 로컬 보관: `data/archives/` 최근 7일
- 원격 보관: `DB_BACKUP_REMOTE_URL`로 지정한 별도 비공개 저장소의
  `db-backup` 브랜치

### 암호화 범위

- 새 백업은 SQL 원문 전체를 Fernet으로 암호화합니다. 사용자·서버 ID, 생일,
  Watch Together 세션, 음악 URL·제목과 테이블 구조가 모두 보호됩니다.
- 운영 중인 `data/bot_database.db` 자체는 암호화하지 않습니다. Pi의 DB 파일과
  `.env`를 함께 가져갈 수 있는 침해까지 막는 구조는 아닙니다.
- 새 백업에는 형식 버전 표식을 붙이며, 기존의 필드 암호화 SQL 백업도 계속
  복구할 수 있습니다.
- `DB_ENCRYPTION_KEY`가 없거나 형식이 잘못되면 새 SQL 백업 생성을 중단하여
  어떤 운영 데이터도 평문 백업에 들어가지 않게 합니다.

### 빈 데이터와 복구

- DB와 로컬 SQL 백업이 모두 없으면 `DB_BACKUP_REMOTE_URL`의 비공개
  `db-backup` 브랜치에서 복구를 시도합니다.
- `DB_BACKUP_REMOTE_URL`이 없으면 공개 코드 저장소로 우회하지 않고 실행을
  중단합니다.
- 원격 복구까지 실패하면 현재는 빈 DB를 만들지 않고 실행을 중단합니다.
- 내려받은 SQL은 별도의 임시 DB에 먼저 적용해 봅니다. 끝까지 정상 적용된 경우에만
  운영 DB 위치로 옮기므로, 손상된 SQL이 기존 DB를 중간 상태로 덮어쓰지 않습니다.
- 암호화된 값이 있는데 키가 없거나 다른 키라서 읽을 수 없으면 암호문을 정상
  데이터처럼 저장하지 않고 복구를 중단합니다. 과거 평문 백업은 계속 읽을 수
  있도록 구분합니다.
- 원격에도 백업이 없는 것이 확인되면 새 DB로 시작하는 방향이 논의됐지만, 안전한
  확인 절차는 아직 구현되지 않았습니다.
- 로컬 SQL 덤프는 권한이 제한된 임시 파일에서 문법과 트랜잭션을 확인한 뒤 전체
  암호화합니다. 암호화 왕복 검사까지 통과한 경우에만 마지막 정상 백업과
  교체하며, 임시 평문은 항상 삭제합니다.
- 자동 백업은 1KB보다 작은 SQL 파일의 원격 업로드를 차단합니다.
- 자동 백업은 SQL 생성, Pi 로컬 보관 또는 원격 `db-backup` 업로드 중 하나라도
  실패하면 실패 상태로 끝나며 `backup.log`에 원인을 남깁니다. 이전 백업을 새
  백업인 것처럼 다시 올리지 않습니다.

## 5. 유지해야 할 데이터·화면 계약

명시적인 기능 변경이 아니라면 다음 형식을 유지합니다.

- Discord 슬래시 명령어 이름과 사용자 응답 방식
- SQLite 테이블과 기존 데이터의 의미
- 버전 표식이 있는 전체 암호화 백업과 기존 SQL 복구 호환성
- `data/music_state.json`의 필드와 복원 순서
- Watch Together URL, HTTP endpoint와 WebSocket 메시지 형식
- 음악 전용 채널의 단일 공개 대시보드, 성공한 단독 링크 요청 정리와 무관한 메시지 보존
- 사용자에게 보이는 기존 명령 이름, 응답 문구와 공개·비공개 응답 방식

SQLite의 WAL 모드는 DB 초기화 시 적용하며, 각 연결에는 `synchronous=NORMAL`,
`temp_store=MEMORY`, `cache_size=-2000` 설정이 적용됩니다.

## 6. 의도적으로 아직 제공하지 않는 것

- Watch Together의 별도 계정, 방장 권한과 초대 링크 접근 제한
- 정상 원격 백업이 전혀 없을 때의 무조건적인 빈 DB 생성
- 운영 SQLite 파일 자체의 암호화
- 모든 하위 Python 패키지의 완전한 잠금 파일

이 항목은 누락된 구현을 의미하지 않습니다. 도입 여부와 기존 사용자 흐름에
미치는 영향을 먼저 결정해야 하는 제품 판단 사항입니다.

## 7. 확인된 후속 판단 사항

1. 정상 원격 백업이 없을 때 새 DB 생성을 허용하는 확인 절차
2. 현재 최소 버전 중심인 일반 의존성을 정확한 버전 잠금 파일로 관리할지 여부
3. 패키지 환경까지 완전히 원자적으로 교체·복구하는 배포 구조
4. Watch Together 초대 링크 자체의 로그인 또는 접근 제한
5. 운영 SQLite 파일 자체를 SQLCipher 등으로 암호화할지 여부
6. Python 3.13 전환 전 음악 재생·TTS·음성 라이브러리 호환성 검증

자동 업데이트는 현재 일반 의존성과 `yt-dlp` 정책을 분리했습니다. 코드 변경 시
일반 의존성을 `-U` 없이 먼저 준비하며, 일일 작업은 `yt-dlp`와 버전이 맞는
`yt-dlp-ejs`만 함께 최신화합니다. YouTube challenge 처리를 위한 Deno는 Pi의
시스템 의존성으로 관리합니다.
실패하면 재시작하지 않고 다음 cron 주기에 재시도하며, 새 코드 재시작 실패 시 직전
커밋으로 한 번 복구합니다. 다만 같은 `bot_env`에 패키지를 설치하므로 설치 도중의
Python 환경까지 완전히 원자적으로 되돌리는 구조는 아닙니다.
새 코드가 정상 기동한 뒤에는 사용 종료된 음성 수신·음성인식·옛 검색·구형 Gemini
직접 패키지를 제거합니다.

음악의 장기 재생·자동재생·UI 작업은 상태 정리 시 취소 완료까지 기다립니다. Cog
종료 중에는 새 UI 작업을 만들지 않습니다.

## DB probe deadline recovery

The readiness policy intentionally replaces the permanent stop for an
isolated fixed-read probe deadline with unavailable-state monitoring. It keeps
503 until the previous reader has actually drained safely and two subsequent
probes succeed less than 15 seconds apart. This recovery state has no overall
elapsed-time or recurrence ceiling. A deadline during pending BUSY recovery,
corruption, late SQLite/OS/cleanup failures and other terminal failures remain
hard; business writes are never retried. The original production timeout cause
is unknown. The owner approved this policy change on 2026-10-18; publication does not establish deployment.

## Discord operational notifications

Failure diagnostics use a bounded `text` code block in message content so the
operator can copy it. They include UTC time, original allowlisted event, feature,
stage, exception category, generated work/incident ID and recovery status when
available. Raw exception messages, traceback locals and user content stay excluded.
Music actor notices include state before/after the failed operation; this does not
claim a later retry recovered. DB notices distinguish pending contention/deadline
recovery from a latched failure. A green recovery notice requires the existing
probe policy's two successful checks, and shares the failure's incident ID.
Time and generated IDs do not bypass the existing 60-second duplicate window.
Exact SQLite configuration steps and admitted lane counts are diagnostic evidence,
not identification of the process holding a lock. Readiness and retry policy are
unchanged.

The optional Discord logging resource restores connected/start notices
and Discord-process project warnings/all errors, including structured probe/task
failures. It sends only allowlisted summaries, never raw message arguments,
tracebacks, URLs, user IDs or secrets, and disables mentions. Queue32, bounded
dedup history128, 60-second duplicate suppression, five-second application send
spacing/timeout and at most one explicit rate-limit retry bound delivery. The
pinned SDK's internal retries enforce a stable nonce. Discord unavailability or
notification-worker admission failure does not fail the core bot. Journal remains
authoritative. The old update/restart panel remains outside this correction.
The destination must be the verified existing log
channel, independently configured from Watch administration.

Watch 웹 진단은 기존 인증 경로에서 검증하되 Discord 관리 채널로 전달하지 않습니다. Bot이 초대를 발급하거나 방을 종료하는 과정에서 실패하면 해당 기능과 확인된 오류 분류를 표시합니다. Watch 서비스 관제와 배포 보호는 별개입니다.

DB와 Gateway는 같은 사건의 기존 카드를 찾을 수 있으면 그 카드를 편집합니다. DB 복구에는 기존 두 번의 성공 판정을 적용합니다. 이전 전송의 성공 여부가 불확실하면 중복 발송하지 않습니다. 재생은 같은 주기의 시도·재생 시작 신호·최종 실패를 구별합니다. 카드 연결은 프로세스 메모리에 한정됩니다.

Music URL processing errors return one safe failure response. Once a Discord send
has been attempted, an ambiguous failure does not trigger a second response.
Selection failures before enqueue may be retried in the same window; concurrent
clicks are serialized. Successful or uncertain enqueue and partial favorite
deletion retain consumption to prevent duplicate effects.

Watch shutdown attempts preserve live-task dependencies, clean
independent resources after close errors, and retry unfinished ownership steps.

## 음악 검색과 운영 제어판

Discord Gateway가 끊기면 봇의 준비 상태는 내려간다. SDK의 READY 또는 RESUMED 이후에도 음악 초기화와 기존 서비스 점검이 모두 성공해야 준비 상태로 복귀한다. Watch 웹 서비스는 자체 준비 상태를 유지한다.

음악 초기화 후 슬래시 명령 동기화에 실패하면 다음 READY 또는 RESUMED 이벤트에서 동기화를 다시 시도한다. 이때 음악 복원은 한 번만 수행하며 진행 중인 동기화 요청을 중복 실행하지 않는다.

연결 관측 기록과 채널 알림은 구분한다. 한 번 끊겼다가 2초 이내에 RESUMED로 돌아오고 최근 반복이나 SDK 이상 신호가 없으면 저널에 기록한다. 60초 안에 다시 끊기거나 중복 단절, 새 READY, 지연 복구, 관측한 오류가 있으면 복구 알림 대상이다. 60초 동안 복구 이벤트가 없으면 진행 중인 중단을 한 번 기록한다. 표시하는 시간은 SDK 콜백 사이의 간격이다.

음악 검색과 URL 추가는 곡별 URL, 제목, 길이, 업로더, 썸네일을 읽는다. 검색 결과 수, 대기열 저장 형식, 다운로드와 재생 방식은 기존 계약을 따른다.

운영 제어판은 봇이 로그를 전달한 뒤 해당 로그보다 아래에 최신 상태를 한 번 게시한다. 연속 알림은 마지막 알림 후 10초 동안 모으며 최대 60초에 한 번 이동한다. 알림이 없는 동안에는 최신 카드의 상태를 60초마다 갱신한다. 이전 카드의 버튼은 정리하고 채널과 다음 카드 링크를 남긴다.

Discord 관리 채널에서 조회하는 대상은 Bot, 백업, 업데이트, 수동 요청입니다. 실행 버튼의 제한은 유지합니다. 이전 메뉴 키는 같은 봇이 게시한 패널을 식별하고 갱신할 때만 사용합니다. 다른 서비스와 호스트의 관제는 기존 웹 상태판에서 담당합니다.
Bot의 가동 시간은 패널 관측 시작부터 계산합니다. CPU는 관측 간격 동안 프로세스가 소비한 시간을 한 코어 기준으로 표시하고 메모리는 Linux 프로세스의 상주 메모리를 사용합니다. Discord 연결과 응답 지연, 명령 동기화를 구분하며 근거가 없으면 미확인으로 표시합니다.

### Discord 화면 구현 기준

discord.py 2.7.1에서 음악은 Components V2의 컨테이너와 텍스트, 버튼 및 선택 메뉴를 유지합니다. 한 메시지에서 V2와 Embed를 섞지 않습니다. 선택 메뉴는 최대 25개, 한 행은 버튼 5개 또는 선택 메뉴 하나로 제한합니다. 검색어와 음량 입력에는 Modal을 사용하고 위험 동작에는 취소와 확인 버튼을 함께 둡니다. 고정 관리 패널과 일반 안내에는 기존 Embed 및 메시지 편집 방식을 유지합니다. 주황색은 강조선에 사용하고 상태는 텍스트로도 알립니다. 배경과 글꼴, 버튼 배치는 Discord 클라이언트가 결정합니다.

[구성 요소 제한](https://docs.discord.com/developers/components/reference) · [메시지와 Embed 제한](https://docs.discord.com/developers/resources/message) · [초기 응답과 지연 처리](https://docs.discord.com/developers/interactions/receiving-and-responding)

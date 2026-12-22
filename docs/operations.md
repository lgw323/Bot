# Raspberry Pi 운영과 복구

## 실행 현황

2026-12-22 확인한 운영 기준이다. GitHub 병합이나 빌드만으로 배포됐다고 판단하지 않는다.

| 대상 | 실행 경로와 확인 방법 |
|---|---|
| discord-bot.service | C# Worker, .NET 10 ARM64. /opt/discordbot/current의 manifest를 검사한 뒤 --production으로 실행한다. 9010의 준비 응답으로 Gateway·명령·음악·DB를 확인한다. Worker 소스 b8415ef, 승인 릴리스 r-7bf65869fbb8e999-87117c98238f8c1f. 직전 C# 복귀판은 f3c605a, r-63acaffa1810698a-87117c98238f8c1f다. |
| watch-web.service | ASP.NET Core 10 ARM64 독립판. 9000 공개, 9001 서명 제어, 9011 상태. 서버당 4방·전체 8방. /opt/watch-relay/active.json의 current와 직전 C# 압축본을 대조한다. |
| discordbot-backup | 독립 Python 런타임과 rotation-v1. 매일 04:00 KST, discordbot-backup.timer가 discordbot-backup-daily.service를 실행한다. 수동 실행은 discordbot-backup.service, 재시도는 별도 타이머이다. |
| 운영 관측 | pi-status와 상태판에서 서비스·예약·최근 결과·시각을 따로 본다. Discord 관리자 채널은 봇 관련 사건만 다룬다. |

Windows에서는 소스를 관리하고 Pi에서는 검토된 릴리스만 실행한다. 시작 전에 중앙 등록표의 PC·GitHub·Pi 참조, 고정된 SSH 호스트 키, 서비스 사용자와 적용된 유닛을 대조한다. 다음 조회는 Pi 로컬에서 수행한다. 원문 로그나 사용자 정보를 외부로 보내지 않는다.

```sh
pi-status
systemctl show discord-bot watch-web -p ActiveState -p MainPID -p NRestarts -p User
systemctl list-timers --all 'discordbot-*'
curl -fsS http://127.0.0.1:9010/health/ready
curl -fsS http://127.0.0.1:9011/health/ready
```

두 서비스의 /health/live와 /health/ready에 표시된 service·release를 승인본과 비교하고 Watch 외부 /health/ready도 확인한다. process_ready, 현재 방·접속자·미처리 초대, 음악과 음성 연결, 백업 지연 및 진행 작업을 함께 본다. 자료가 오래됐거나 비어 있으면 미확인으로 표시한다.

## 음성 장애 확인

동일 Correlation ID의 상태 변경 수와 실제 실패 시도를 구분한다. Work ID별 최초 실패와 최종 실패를 세고, 제어 명령으로 취소된 작업은 재접속에 포함하지 않는다. 상세 카드의 종료 코드 미관측은 정상 종료를 의미하지 않는다. DAVE v는 op 4 협상 값, 전환은 op 22 수신 수다. voice1의 거절은 op 31 송신 요청 수, voice2의 재참여는 소켓 쓰기 완료 횟수다. 서버의 재참여 완료 횟수는 알 수 없다. 최초·최근 실패의 작업 번호와 현재 재생 시도를 대조한다. 실패 당시 5분 누계와 주기 내 Worker 시도·연결 성공, SDK 재접속 차단 수·op 9 수신을 구분한다. 취소한 작업은 사용자 조작과 시스템 종료를 나눈다. RTP 간격은 로컬 UDP 쓰기 완료 시점 기준 최근 256개이며 일시정지·곡 사이 무음과 공백이 포함될 수 있다. 송출 직전 FFmpeg 상태와 마지막 쓰기 시각은 오류 발생 시점 기준이다. 원문 이벤트·음원·음성 데이터는 수집하지 않는다.

[Discord.Net 3.20.2](https://github.com/discord-net/Discord.Net/tree/be2c8de62d27e38c4e886c209eb1fd9fe4fca1f4)에서 [참여자 목록과 C 문자열](https://github.com/discord-net/Discord.Net/pull/3288), [전환 번호](https://github.com/discord-net/Discord.Net/pull/3306) 및 동일 연결의 큐 반환·무음·짧은 스트림 처리를 보정한다. 상위 버전 교체 전 패치별 반영 여부와 스킵·재협상·RTP 연속성을 다시 확인한다. [libdave 1.3.0 변경](https://github.com/discord/libdave/commit/6bc06a0a32badf6fe2114da081fc552621c24b34)으로 Welcome은 3인자, Proposals는 5인자다. voice2는 세션에 같은 채널 참여자를 등록하고 op 11·13으로 갱신한다. 이전의 호출별 명단 인자는 호환되지 않는다. Windows·ARM64 모두 고정 1.3.0과 함께 검증해야 한다. 구버전 네이티브 파일로 개별 교체하지 않는다.

[Voice 종료 코드](https://docs.discord.com/developers/topics/opcodes-and-status-codes#voice-voice-close-event-codes)에서 4014·4021·4022는 자동 재접속 금지다. 4001~4005·4011·4012·4016·4017·4020은 설정과 요청을 먼저 점검한다. 4006·4009는 새 세션, 4015는 서버 장애다. 4015에서 권장하는 Resume은 현 SDK가 재연결 시 DAVE 세션을 폐기하므로 사용하지 않고 Worker가 제한적으로 새로 협상한다. [DAVE 전환](https://daveprotocol.com/)은 초기 ID 0 또는 op 22 실행 시 송신 키를 전환한다. 실패 브레이크의 한도는 직접 설정한 보수적 기준이며 Discord의 허용량을 추정하지 않는다.

12월 22일 19:35:39 KST의 4021은 첫 연결에서 전환 97·거절 요청 98 뒤 발생했다. 19:35:43 재송출 후 19:35:53 취소는 같은 사건의 후속 상태다. 당시 최초 거절의 종류는 기록되지 않았다. Windows 시험 앱에서 구 바인딩으로 Welcome 실패 2회와 재참여 송신 1회 후 차단을 재현했다. 바인딩을 교정하고 같은 채널에서 한 명의 입장과 재입장에 각각 1초 시험음을 보냈다. 두 번 모두 청취자가 잡음 없이 들었고 실패와 재참여는 0회였다. 장시간 음악·다인 청취는 별도 확인한다.

- Pi ARM64 격리 시험에서는 20 ms 합성 프레임 200개씩 두 곡을 보내고 공급을 한 번 90 ms 지연했다. SDK Opus와 로컬 UDP를 통과한 120 ms 큐에서 곡 경계의 RTP 순번·시각 불연속은 1회에서 0회로 줄었다. 60 ms에서는 무음 보충이 필요했고 240 ms에서는 송신 간격 개선이 뚜렷하지 않아 120 ms를 유지한다. 이 시험은 Discord 중계와 수신단을 포함하지 않는다.
- 청취 확인은 허가된 곡 두 개로 한 번만 진행한다. 먼저 60~100%에서 30초 이상 재생하고, 동의한 참여자 한 명의 입퇴장 시 안내·더킹·음량 복귀를 확인한다. 일시정지·재개와 다음 곡 전환 후 30초 이상 듣는다. 고음량 증폭은 별도로 분리한다. 이상이 생기면 KST 시각과 조작·증상만 대조한다.

## 배포와 독립 복귀

1. [승인 도구 절차](../deploy/runbooks/approved-operators.md)의 버전별 조건을 확인한다. 원격 main의 검토한 SHA와 직전 비공개 승인 번들에서 새 번들을 작성한다. 공개 소스, 비공개 승인 커밋, ARM64 파일 목록 해시, manifest 해시는 서로 다르다. 기존 Git 이력과 직전 압축본을 보존한다.
2. [Watch 절차](../deploy/runbooks/watch-independent.md)로 별도 승격한다. 방·목록·초대·작업을 확인한다. 교체 중 Bot PID를 유지한다. 이전 C# 압축본의 파일 목록과 복원, 대기 거래 없음, 외부 준비 응답을 확인한다. Python 복귀판이 필요한 상태에서는 Bot을 교체하지 않는다.
3. Worker는 기존 검증기와 신뢰하는 루트 소유 승인서·실행 경로가 모두 필요하다. [자산 생성기](../deploy/tools/build_operator_assets.py)로 24개 자산과 운영 런타임을 대조한다. [실행기](../bot/worker_release.py)는 현재 포인터와 Python·C# 양쪽 manifest를 검사한다. discordbot-deploy가 격리 빌드·시험을 하고 discordbot이 /var/lib/discordbot에서 실행한다. systemd LoadCredential로 필요한 자격만 전달한다. .env를 사용하지 않는다. 기존 Bot 정지 전에 검증한 후보의 `DiscordBot.Worker --check-production-db`를 서비스 UID·GID로 실행한다. 자격증명이나 Gateway 연결 없이 기존 DB를 읽기 전용으로 열어 저널, 스키마, 제약과 행을 검사한다. 실패하면 전환하지 않는다.
4. 별도 백업 작성기의 복원을 먼저 확인한다. 수동 요청·미완료 거래·백업 재시도가 없어야 한다. 음성 사용 중 중단을 별도로 승인한 경우 외에는 재생 종료를 기다린다. 진행 중이던 곡과 대기열이 있다면 재개 상태를 점검한다. 잠금 순서는 controller.lock, operations.lock이다. 기존 잠금 파일을 지우지 않는다. 타이머를 보호하고 6시간 미만의 검증된 백업을 확보한다. 기존 Bot의 PID·cgroup·잠금 반환과 정지 시점 DB 및 상태 사본 검증 전에는 새 Bot을 실행하지 않는다.
5. 준비 응답과 Gateway, 등록 명령 8개와 음악 아이콘 14개, 기존 채널·승인 설정·보관함 순서·관리 서버 XP 차단·패널·Watch 제어와 알림 영수증을 확인한다. 신규 서버를 자동 승인하지 않는다. 기존 Python 운영판의 ‘🛠️ 서비스 상태 제어판’은 발행 기록의 채널·메시지·세대, 작성 봇과 구 메뉴 9개·버튼 4개가 일치할 때만 같은 메시지를 Bot 전용으로 갱신한다. 다른 메시지를 제목만 보고 가져오지 않는다. Watch PID와 복귀판을 다시 확인한다. 이전 Python CLI의 예약 차단과 정상적인 업데이트 성공은 구별한다.
6. 연결이 끊기면 observe로 직전 작업을 조회한다. 코드 장애는 같은 승인 쌍의 rollback으로 이전 실행 경로와 타이머를 복원하고 최신 DB를 그대로 둔다. 연속 기동 실패로 systemd 시작 제한이 걸리면 포인터만 복귀해도 서비스는 중지 상태일 수 있다. 제한 시간이 지난 뒤 미완료 거래와 승인 쌍을 다시 확인하고 rollback을 마친다. 준비 응답과 예약 복원까지 확인한다. 새 상태를 이전 코드가 읽을 수 있는지와 중복 알림 위험을 먼저 검토한다. 직전 C# 판은 관리자 패널 형식을 그대로 사용한다. Codex 상태 패널은 갱신이 멈추므로 표시된 마지막 확인 시각을 확인한다. 재승격 전까지 기존 메시지와 영수증을 보존한다. 설치본 하나와 검증된 직전 복귀본을 서비스별로 분리한다.

과거 V1의 cron·수동 pip 갱신·공동 재시작, 초기 구축용 스크립트와 staging 도구는 현행 배포 경로에서 제외한다. Python은 기존 Bot 복귀, 미디어 도구, 승인 검증, 상태 변환과 백업에 필요하다. FFmpeg·Opus·DAVE·yt-dlp·Deno·gTTS의 실제 실행 계정과 버전을 확인한다. 공급자 장애는 같은 승인 입력과 격리한 공개 시험 음원으로 구분하고 검토한 의존성·wheel 잠금과 복귀판을 함께 준비한다. 실패 시 정상 버전을 유지한다.

## 보존과 복원

- 공유 SQLite 스키마 5를 유지한다. Worker는 운영 DB의 기존 DELETE 또는 WAL만 허용한다. DELETE는 롤백 저널 방식이다. 시작할 때 저널을 바꾸지 않는다. 두 방식 모두 Watch와 쓰기가 경합할 수 있으므로 기존 잠금 대기와 재시도 한도를 유지한다. 쓰는 중인 DB 파일 하나만 복사하지 않는다. 온라인 스냅샷의 무결성·외래 키·이전 기록과 업무 데이터, 캡처 전후 상태가 일치해야 한다. Watch는 Bot 정지 뒤에도 쓸 수 있다. 시청 소유권과 임대는 Watch만 갱신한다. Bot이 소유권을 회수하거나 임의로 만료 처리하지 않는다. 정지 WAL 도구는 합성 검증 전용이다.
- discordbot-backup-state.socket은 백업 계정만 접속할 수 있다. Bot 계정의 전용 읽기 서비스가 허용된 상태만 제공한다. 장애 시 소켓과 템플릿 유닛, 어댑터 지문을 대조한다. Codex 디렉터리와 상태 파일의 권한을 완화하지 않는다. 상태 루트가 2770이면 새 하위 디렉터리가 setgid를 물려받을 수 있다. 배포 전에 서비스 UID·GID 소유의 실제 state/codex 경로를 0700으로 준비한다. 2700이면 감시 루프의 엄격한 권한 검사에 실패한다. 소유권·링크·내용을 확인하고 상속 비트만 제거한다. codex-alerts.json은 0600을 유지한다.
- 기존 통합 복구 비밀번호와 비공개 Bot-Data의 db-backup 브랜치를 사용한다. V2는 SQL 전체를 암호화한다. [작성기](../src/discordbot/storage/adapters/recovery.py), v2_order와 [상태 어댑터](../src/discordbot/storage/adapters/worker_state.py)를 함께 검증한다. Worker 상태가 있으면 서버 설정·재생·관리 사건·요청 결과·발송 영수증·Codex 예약을 DB와 한 쌍으로 관리한다. 이전 DB 전용본에 없는 상태가 복원됐다고 간주하지 않는다.
- 통합 복구 도구 recovery-tools의 270ce28 호환판을 사용한다. 감시와 외부 발송을 차단한 새 비공개 경로에서 원격 암호문과 메타데이터를 다시 받아 지문을 확인한다. 기존본은 DB 검증, 결합본은 restore_pair와 동일한 쌍 검증까지 수행한다. integrity_check, foreign_key_check, 마이그레이션 5건, XP·생일·보관함 rowid·음악 설정·서버별 상태와 영수증을 대조한다. 복구 비밀번호가 없거나 출처가 불명확하면 새 키나 빈 DB로 덮지 않는다.
- 손상이 의심되면 양쪽 기록자를 정지하고 DB·WAL·SHM·상태 원본과 권한을 보존한다. 마지막 정상 시점 이후 예상 손실과 후보 검증 결과를 확인하고 별도 결정 후에만 운영 데이터를 교체한다. 만료된 시청 세션을 그대로 열거나 불확실한 알림을 재발송하지 않는다.
- 보존은 KST 기준 로컬 7일, 원격 30일 및 직전 6개월과 당월의 마지막 검증본이다. 신규 게시·독립 복원 성공 후에만 만료본을 순환한다. 보호 사본·실패 증거·최신본을 제외한다. 기존 재시도 티켓과 RPO 25시간을 유지한다. 04:00 전환 시 기존 00·12시 재정의를 함께 회수한다. 수동 서비스의 98-daily-mode.conf는 BACKUP_DAILY=1로 관측 기준을 일치시킨다. 예약 시각·데이터 시각·검증 시각을 각각 확인한다. Persistent 타이머가 누락된 회차를 즉시 처리하는 동안 다음 시각이 비어 있을 수 있다. 마지막 트리거·실행 중인 작업과 해당 회차의 기존 성공을 확인한다. 중복 실행을 피하고 다음 시각이 확인될 때까지 이전 예약을 복구할 수 있도록 보존한다. 첫 정기 원격 복원까지 이전 경로를 보존한다.

## 장애와 권한

- 서비스 계정과 개별 채널의 유효 권한을 확인한다. 일반 채널은 읽기·쓰기·임베드·첨부, 음악 채널은 정리와 음성 연결·말하기 권한을 구분한다. 생일 전체 멘션은 대상 채널의 MENTION_EVERYONE만 검토한다. 포괄 권한을 부여하지 않는다. Codex는 소유자와 봇의 조회·기록·전송 및 다른 멤버의 열람 차단을 확인한다. 관리자와 서버 소유자는 덮어쓰기를 우회할 수 있다.
- 관리자 카드의 상관 ID로 API 거부·시간 초과·음성 협상·추출기·DB 경합·저장소 장애를 구분한다. 도구의 403 문자열만으로 원인을 확정하지 않는다. DB가 다시 응답해도 검사 기한과 실제 준비 상태를 함께 본다. 표시 자료가 오래되면 수집기와 발행 권한부터 점검한다. discordbot-panel-status.timer는 30초마다 [상태 변환기](../bot/project_status.py)를 실행한다. 최신 v2 관측에서 Bot 관련 항목만 내보낸다. Watch 복귀 파일의 지문이 다르거나 전환 중이면 보호 상태를 미확인으로 둔다.
- Codex는 감시 루프와 API 응답, 판정과 상태 저장을 확인한다. 첫 실행·재시작 때 누적 발송하지 않는다. 권한·대상 불일치와 상태 손상은 복구본을 대조한 뒤 재개한다. 실채널에 장애나 혜택을 합성해 보내지 않는다.

- Codex는 65초마다 feed와 forecast를 번갈아 조회한다. 최소 간격은 62초, HTTP 제한 시간은 12초다. 429는 Retry-After 또는 기본 5분을 지킨다. 한 번의 실패는 지연·조회 실패로, 한 API 3회 또는 양쪽 각각 2회 연속 실패는 장애로 표시한다. 마지막 양쪽 확인은 API별 최종 성공 중 이른 시각이다. 5분 이상 갱신되지 않으면 상세 기록, Gateway와 관리자 진단을 함께 확인한다. Worker가 멈춰도 Discord 상대 시간은 흐른다.
- 일반 패널 편집은 약 130초, 상태·사건 변경과 재접속은 다음 감시 회차에 반영한다. 고정 권한이 없어도 사용한다. 상태 파일의 Panel은 관리자 패널과 별개의 메시지·세대 기록이다. 발행 응답 유실 시 채널 이력과 작성 봇·버튼 세대를 대조한다. 미확인 발행, 권한 오류, 불일치 시 임의 재발행하지 않는다. 채널 변경·손상 시 파일을 지우지 말고 원본과 V2 복원본, 실제 메시지를 격리 대조한다.
- codex-alerts.json v1의 선택 확장 Activity는 최근 이틀 안에 본 게시물 키 최대 2,048개와 변경 시점 기준 30일·최대 512건을 보관한다. 4 MiB 한도에서는 통계 목록을 먼저 비운다. V2 파일 목록과 총량 13 MiB는 그대로다. 직전 Worker는 추가 필드를 건너뛰며 재저장 시 통계·패널 ID가 빠질 수 있다. 재승격 시 기존 패널을 대조하고 통계 기준선을 다시 설정한다. 복귀 시 운영 DB나 발송 기록을 과거본으로 덮어쓰지 않는다.

## 설치본 검증

소스 전체 시험을 먼저 수행한다. 설치 후보의 app 경로에서는 검토한 인터프리터로 아래 범위를 실행한다. 제외한 두 모듈은 원본의 Git 및 도구가 필요하다. 설치본에 개발 도구를 복사하지 않는다. 실제 승격은 [승인 작업자](../deploy/tools/prepare_approved_fix.py)의 음악 시험과 판정 기준도 따른다.

```sh
python -B -m pytest tests/integration/operations --confcutdir=tests/integration/operations --ignore=tests/integration/operations/test_a9_local_harness.py --ignore=tests/integration/operations/test_a9_candidate_packet.py -p no:cacheprovider -q -W error::RuntimeWarning -W error::pytest.PytestUnraisableExceptionWarning -o xfail_strict=true
```

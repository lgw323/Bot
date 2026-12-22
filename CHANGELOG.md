# Changelog

## 2026-12-22 - C# Worker와 독립 Watch 배포 후보

- 카드 생성용 스레드를 재사용하고 Pi Worker의 스레드 풀 대기 중 CPU 소모를 줄이도록 설정했습니다.
- 시험 중 주입한 장애는 카드와 상세 화면에 모의 장애로 표시하고 실제 음성 실패 건수와 상태 갱신 횟수를 나눠 기록합니다.
- 8개 명령과 서버별 승인, 음악·커뮤니티·관리 패널, Codex 알림을 C# Worker에 연결했습니다. 신규 서버는 승인 전 비활성이고 관리 서버에는 XP를 지급하지 않습니다.
- Watch는 서버별 4방, 전체 8방으로 제한합니다. 복귀본이 Python에 의존하는 동안 Bot 전환을 차단합니다.
- Worker 승인 시 원격 커밋, ARM64 파일과 Watch 복귀판을 대조하고 정지 후 DB 복사 전후의 상태가 일치하는지 확인합니다.
- V2 백업에서 보관함 rowid와 상태 파일을 함께 검증합니다. 운영 전환 여부는 설치 영수증과 상태판에서 확인합니다.

## 2026-12-20 - DiscordBot 3차 개선 (로컬 검토)

- 관리 패널을 Bot·백업·업데이트·수동 요청으로 좁혔습니다. 외부 서비스 표시 전용 판독기를 정리하고 과거 패널 인식과 배포 보호를 유지했습니다. Watch 연동 오류와 서버 자체 진단을 구분합니다.
- 음성 퇴장과 보관함 삭제에 확인을 추가했습니다. 이번 실행에서 확인한 최근 저장 순서, 페이지·전체 선택, 분위기와 아티스트 반복을 고려한 추천을 반영했습니다.
- 음악·커뮤니티·초대와 관리자 안내를 정리했습니다. DB·Gateway의 같은 사건은 기존 카드를 갱신합니다. [제품 및 검증 기준](docs/product-spec.md)을 참고하세요.
- Windows 격리 회귀 2,810건 통과, 34건 환경 제외, 경고 4건입니다. 운영 배포와 실제 Discord 송출은 진행하지 않았습니다.

## 2026-12-19 - DiscordBot 2차 개선 (로컬 검토)

- 검색과 신청을 분리하고 음성 채널 이동·공동 조작 권한을 실행 직전에 확인합니다. 단독 YouTube 링크만 자동 신청합니다.
- 입장 안내를 현재 곡에 섞고 안내 중에만 음악을 낮춥니다. 음악 채널의 채팅 경험치를 제외하고 생일 목록의 공개·개인 응답을 확인했습니다.

## 2026-12-18 - DiscordBot 1차 기술 개선 (로컬 검토)

- 음악 재생 한 주기의 시도와 최종 결과를 관리자 카드 한 장으로 연결하고 상세 권한을 재확인합니다.
- 독립 Watch 버전과 수동 요청 조건 표시를 바로잡고 백업 일정, 복원 근거, 배포 전 검증 조건을 분리합니다.

## 2026-12-16 - Watch 전환기 종료 후 복구

- 전환기 종료 후 미완료 거래가 있으면 독립된 보호 유닛에서 자격증명을 새로 받아 복구합니다. 거래가 없는 중복 호출은 자격증명을 읽지 않습니다.
- 운영 진입점과 같은 관리자 systemd 회귀 시험을 추가했습니다. Watch 서버와 Bot 실행 파일은 그대로 유지합니다.

## 2026-12-16 - WATCH RELAY 독립 운영 시작

- Pi 5에서 Watch만 ASP.NET Core 10 ARM64로 전환했습니다. Python Discord Bot의 실행 프로세스와 기존 공개 경로, 공유 SQLite 형식을 유지했습니다.
- 기존 Python은 최초 복귀판입니다. Bot 단독 승격 조건과 전환기 종료 후 확인 절차는 [Watch 운영 기록](deploy/runbooks/watch-independent.md)을 따릅니다.

## 2026-12-16 - WATCH RELAY 격리 검증

- 공유 플레이어에서 장거리 탐색 중 자동 재로드를 제거하고 재생 진행, 시간 초과, 최신 명령과 개인 재시도를 구분했습니다. 일반 Chrome과 공식 IFrame을 비교하는 로컬 진단기를 추가했습니다.
- 독립 ASP.NET Core 10 서버에서 JSON 처리와 연결 종료 비용을 줄이고 ARM64의 단계별 컴파일 설정을 조정했습니다. Python Discord Bot과 기존 SQLite 형식을 유지합니다.
- 로컬 Python Watch와 C#에 서명된 새 방 개설 차단 및 상태 조회를 추가했습니다. 독립 설치·압축 복귀, 배포 중단 복구와 분리 모드의 Bot 단독 제어를 격리 검증했습니다. 이 시험 당시에는 공동 배포를 유지했습니다.

## 2026-12-16 - 검증 도구와 문서 분리

- 소스 전용 실행기와 점검 코드를 `scripts/review/rebuild/`로, 승인 거부용 합성 입력을 `tests/fixtures/`로 옮겼습니다.
- 종료된 단계별 기록은 Git 이력으로 조회합니다. 기존 요구사항, 운영 계약과 시험 경계를 유지했습니다.

## 2026-12-14 - Bot·Watch 운영 도구 관리

- PC 배포 실행기와 전환·복구 도구를 정식 소스에 통합하고 운영 입력 지문 검사와 격리 재현 시험을 추가했습니다.
- 현재 설치본 하나와 직전 정상 압축본 하나를 관리합니다. 백업 순환은 원격 게시와 격리 복원 검증 뒤에 수행합니다.

## 2026-12-12 - 자동추천 개선

- 마지막 곡을 건너뛰어도 추천을 이어간다. YouTube 믹스와 곡명 속 장르·분위기 단서, 요청자가 끝까지 들은 신청곡을 참고한다.
- 최근 50곡과 다른 주소로 올라온 같은 곡을 비교한다. 다국어 곡명을 보존하고 같은 가수의 다른 곡도 후보에 넣는다.
- 믹스가 비거나 응답이 늦으면 제한된 횟수로 다른 검색을 시도한다. 동시에 들어온 직접 신청은 추천보다 먼저 처리한다.

## 2026-12-12 - 음악 요청 정리와 재생 상태 복구

- 전용 채널에서 곡이 추가된 뒤 공개 패널 갱신을 기다리고, 해당 단독 링크만 삭제한다. 실패한 요청·빈 재생목록·일반 대화는 보존한다. 삭제 실패는 음악 요청과 구별해 기록한다.
- 빈 조회가 추천 재생을 취소하지 않게 하고, 추천 버튼을 연속으로 눌러도 각 조작의 결과를 안내한다.
- 음성 안내 생성 실패와 재시도 시점이 겹쳐도 재생을 이어간다. 다음 곡을 준비하면 이전 오류 표시를 지우고, 음성 채널 정보가 없을 때 무관한 퇴장을 입장으로 처리하지 않는다.

## 2026-12-11 - 음악 주크박스와 비공개 보관함

- 현재 곡과 표지 아래에 경과·전체 시간, 재생 제어와 다음 두 곡을 배치했다. 서버 인기곡 세 개는 선택 메뉴에서 바로 요청할 수 있다.
- 음량 버튼을 누르면 비공개 입력창이 열린다. 설정한 값은 다음 음악 재생부터 적용된다.
- 비공개 검색·보관함·대기열에도 곡 미리보기와 순번을 표시한다. 보관함은 선택 곡 수와 삭제 모드를 구분하고, 대기열은 편집한 결과를 같은 화면에 표시한다.
- 재생 위치만 변하면 약 20초 간격으로 공개 패널을 갱신한다. 정지된 화면과 중복 렌더의 게시를 생략하고, 채널에 사용자가 보낸 URL 요청 원문을 보존한다.
- 직전 Components V2 패널의 메시지와 아홉 개 고정 버튼 ID를 재사용한다. [운영 가이드](docs/operations.md#공개-음악-패널-전환)

## 2026-12-10 - 대화 요약 종료

- `/요약`, 요약용 대화 수집과 Gemini 호출을 제거했다. 기존 설정으로 전환할 수 있으며 새 설치에는 Gemini 키가 필요하지 않다. 생일 알림은 기존 메인 채널로 계속 전송한다.

## 2026-12-07 - 공개 음악 플레이어

- 전용 음악 채널의 공개 패널을 Components V2로 전환해 곡·아티스트·표지, 진행 시간과 다음 곡을 함께 표시한다. 기존 음악 버튼과 비공개 검색·보관함 동작을 유지한다.
- 기존 Embed와 새 패널을 음악 버튼으로 식별하고 메시지 단위로 콜백을 복구한다. 전환과 Embed 롤백 절차는 [운영 가이드](docs/operations.md#공개-음악-패널-전환)에 기록했다.

## 2026-12-07 - 관리자 로그 패널과 명령 동기화

- 운영 목록에서 레거시 Astral을 운영 상태판으로 교체한다. 이전 목록이 달린 패널은 같은 메시지에서 갱신한다.
- 음악 초기화 뒤 슬래시 명령 동기화에 실패하면 다음 READY 또는 RESUMED에서 명령 동기화만 다시 시도한다.

## 2026-12-02 - 세션 정리와 설치본 검증

- 고급 요약 모달 전송 중 종료나 교체가 겹쳐도 원래 취소와 전송 오류를 처리하고, 각 모달을 한 번만 정리합니다.
- Watch 세션의 WebSocket 메시지 처리와 만료 판정을 정리했습니다. 음악 검색 대기 요청 거절, 음성 참여 시간 정산, Discord 로그 리스너 해제는 각각 한 곳에서 처리합니다.
- 운영자용 타이머 설정 테스트를 전체 소스 검증에서 실행합니다. Pi 설치본 검증이 번들에 없는 운영 도구를 불러와 중단되던 문제를 수정했습니다.

## 2026-11-28 - Discord Gateway recovery

- Distinguish an isolated, brief session resume from repeated disconnects, a new session, delayed recovery and SDK failure signals. Record the observed transitions in the journal and retain operator notices for degraded cases.
- Mark the Discord service unready during a disconnected session. Restore readiness only after READY or RESUMED and the existing feature and health checks succeed.

## 2026-11-20 - Music requests, log panel placement and reviewed releases

- Music requests extract the URL, title, duration, uploader and thumbnail from each result. Large format lists no longer exhaust the lookup output allowance for ordinary videos and playlists.
- After delivering new bot logs, the operations panel posts one fresh card below them. Older cards link to the current channel and their successor. Quiet channels receive in-place status refreshes.
- The panel covers six running services and the backup, update and manual-request timers. It reports readiness for the two services that expose it and systemd evidence for the others.
- Bring the deployed recovery and operator controls into the public source tree. A reviewed merge can be compared to the currently approved release and promoted locally using the existing ARM64 wheels. See the [Pi operations guide](docs/operations.md#승인한-코드-배포).

## 2026-10-28 - Request recovery, cleanup and diagnostic delivery

- Return one safe response for unexpected music URL processing failures. Permit
  a new selection attempt after a definite pre-enqueue rejection, while retaining
  consumption after success, ambiguous enqueue or partial favorite deletion.
- Clean independent Summary/Watch resources after shutdown failures and retry
  unfinished cleanup. Retain the Gemini session until transport close succeeds.
- Preserve music request/selection stages and typed Summary/Watch error events.
  Forward bounded Watch-web diagnostics over authenticated loopback status calls
  to the existing Discord notifier, without credentials or Discord login in Watch.
- Repair the Watch cleanup test fixture. Internal audit inventories and local
  execution evidence are maintained separately from this public change.
- These are local source changes. Deployment and live Discord/ARM64 validation
  are separate; the historical intermittent subprocess timeout remains unexplained.

## 2026-10-27 - Copyable Discord failure and recovery diagnostics

- Keep DB contention and music failure event names in bounded plaintext code blocks,
  with UTC time, stage, allowlisted exception category, work/incident identity and
  recovery status. Include DB recovery only after the existing two-probe policy.
- Retain music actor exception types and before/after state without exception text,
  track URLs, user identifiers or private payloads. Retain the exact fixed SQLite
  configuration step and queue admission counts for subsequent investigation.
- Keep readiness, retry, queue bounds, duplicate suppression and delivery nonce
  semantics. This improves diagnosis; the production lock owner and historical
  music connection failure cause remain unconfirmed. No deployment is included.
- Contain notification formatting/enqueue errors so they cannot mask an original
  music command failure. Count dropped notices without printing the private record.

## 2026-11-20 - 운영 릴리스 승인 기반 타이머 설정

- 자동 업데이트가 관리자가 승인한 로컬 Git 번들을 사용하도록 설치 절차를 추가했습니다.
- 첫 업데이트가 운영 버전을 유지했는지 확인한 뒤 두 타이머를 활성화합니다. 수동 요청이
  없는 동안에는 매분 릴리스 검증을 반복하지 않습니다.
- 운영 Pi에서 첫 업데이트 결과 `ok/unchanged`, Discord·Watch의 실행 식별자 유지,
  두 타이머의 `active/waiting`과 부팅 시 자동 시작을 확인했습니다.

## 2026-11-10 - Watch Together family favicon

- Add a self-contained SVG favicon with a light play symbol and a teal accent on
  a charcoal square, matching the existing personal-service icon family.
- Preserve player behavior and the existing CSP; no new asset route or external
  request is required. Production deployment and independent health checks completed on 2026-11-10.

## 2026-10-27 - Local cutover tests and guarded source runner

- Publish the synthetic cutover controller, byte-pinned stopped-WAL helper and
  their model, owned child worker and regression tests as one dependency set.
- Keep the worker credential boundary usable in installed layouts without the
  source-only root conftest, and provide a guarded local test command.
- Preserve application runtime and current publication/closure records; host
  execution and deployment remain separate decisions.

## 2026-10-18 — V1 실행 경로 정리와 비교 참조 보존

- Git에서 정확히 복구 가능한 V1 소스 26개와 V1 전용 테스트 19개를 제거하고,
  혼합 characterization의 V2 검사는 유지했다. 폐기 테스트 목록과 출처는 P11 정리 기록에 남긴다.
- 필요한 Engagement·Music 9개 참조는 DB 참조와 같은 격리 namespace에 보존했다.
  세 파일의 절대 DB import만 바꾸고 원본·실행 SHA256과 import 전 검사를 추가했다.
- 공통 DB fixture와 자격 증명 canary에서 기존 V1 실행 경로 의존성을 제거하고,
  현재 README 실행 안내와 향후 source export 목록을 V2 경계에 맞췄다.
- V2 runtime, 데이터 형식, Pi 서비스와 기존 rollback release는 변경하지 않았다.

## 2026-10-15 - Local venv alias copy remediation

- Preserve venv alias payload hashes, ordinary modes and timestamps without copying privileged bits or extended attributes; retain path/link checks and deployment security restrictions.
- Add bounded redacted nested-copy diagnostics and local Windows/POSIX/seccomp regressions. Independent review and new-candidate installation remain pending; frozen dc5d and production are unchanged.

## 2026-10-15 - Recovery promotion source-sidecar rejection

- Reject recovery candidates with WAL/SHM/journal entries and recheck source state before replacement, preventing main-file-only promotion from omitting a live candidate's latest WAL writes. Source files and sidecars are never checkpointed, normalized or deleted.
- Add actual WAL/race regressions and characterize post-replace failure outcomes. Local RED/GREEN verification completed; independent review remains pending. Frozen candidate and production are unchanged.

## 2026-10-09 - Required media dependency pins

- Complete the deployment pin policy for existing `yt-dlp[default]` requirements with approved `brotli==1.2.0`, `mutagen==1.48.1` and `pycryptodomex==3.23.0`.
- Retain the incomplete 61-wheel evidence and prepare a separate 64-pin ARM64 wheelhouse with recursive extras verification; no runtime behavior, installation or deployment change.

## 2026-10-09 - Installed admission history boundary

- Split the A9-BT1 mixed test into mandatory source-history proofs and installed current-routing coverage, preserving every original assertion and all other cases. Exact two-module installed exclusions remain unchanged.
- Extend lane partition regressions and documentation; retain disposable local-Git and isolated-interpreter tests in installed admission. Local verification and independent review remain distinct gates.

## 2026-10-09 - Bounded admission test selection

- Share exact pre-collection exclusions for the two approved A9 source measurement modules between LocalDeployment and the production candidate verifier. Both modules remain mandatory source regressions; full source review and installed admission are separate required gates.
- Add command-control and collection-partition regressions, preserving future operations tests, warnings, timeout and verifier xfail strictness. Builder payload, archive validation and release identity are unchanged. Local self-tests do not authorize deployment or independent closure.

## A8R4 backup telemetry freshness

- Advance backup age from sampled local metadata mtime; report existing unknown age -1 / RPO 1 when sampling stops, fails, or the intended H2 DB latch is terminal. No new DB probes or automatic recovery.
- Validate missing/invalid mtime and cover clock passage, metadata publication, cancellation/shutdown and unchanged readiness/retention boundaries with synthetic regressions.
- Local remediation only; Phase 8 stays FAIL and M4 awaits independent verification. M1-M3 stay CLOSED; A9 stays separately BLOCKED.

## A8R3 exact release inventory

- Exclude only release-root manifest metadata during validation and only the root build marker during inventory creation. Nested manifest.json, candidate.json and .building payloads retain exact checksum coverage.
- Add 59 synthetic validation, activation, current-pointer, build/publication/reuse and supported-layout regression cases; preserve release and backup retention and rollback contracts.
- Local remediation only; Phase 8 remains FAIL, M1/M2 stay independently CLOSED and M3 awaits independent verification. No production cleanup or deployment.

## A8R2 verified backup retention

- Validate recovery candidates before the eight-backup floor and before advancing latest; preserve the prior latest and the new snapshot even outside filename ordering.
- Reuse isolated restore validation, retain rejected artifacts for operator inspection, and plan all deletion before pruning. Add 36 synthetic corruption, publication, cancellation and retention boundary tests.
- Local remediation only; Phase 8 stays FAIL, M1 remains independently CLOSED and M2 awaits independent verification. No production cleanup or deployment.

## A8R1 published release retention

- Count only published manifests without `.building` toward the four newest release floor; retain the existing directory-mtime ordering.
- Reuse cleanup policy after deployment, preserving current/rollback/activation targets, seven-day published retention and one-day incomplete grace. Add 78 synthetic boundary cases; no real release cleanup or deployment.
- Local remediation only; Phase 8 stays FAIL and A8-M1 remains OPEN pending independent verification.

## A7R2 retire pause intent with its music session

- Clear saved pause intent at logical session retirement, so exhausted reconnect recovery cannot silence a queued or later successor. Same-session retries, TTS and reconnect still retain user pause intent.
- Add 30 synthetic regression cases for acquisition/start failures, retry exhaustion/success, successor timing, stale callbacks, TTS and loop transitions; preserve the unchanged A7/A7V1 probes.
- Local remediation only; Phase 7 remains FAIL, M1 stays independently CLOSED and M2 awaits independent verification. No production access or deployment.

## A7R1 preserve paused music across TTS reconnect

- Retain saved music pause intent when voice disconnects during TTS or reconnect preparation; queue, logical session, position and cancellation ordering stay unchanged.
- Add 20 synthetic Cog/Actor regression cases covering playing/paused music, TTS phases, repeated disconnects, stale callbacks, reconnect announcements and session termination.
- Local remediation only; Phase 7 remains FAIL and A7-M1 awaits independent verification. No production access or deployment.

## A5R1 Summary cancellation notification failure

- Preserve native cancellation when its single private Discord notification fails or times out; retain bounded delivery and redacted delivery-failure telemetry.
- Add 11 synthetic cancellation, notification, deadline/provider-error and result-handoff regressions. Existing Summary contracts and cleanup remain unchanged.
- Local remediation only; Phase 5 remains FAIL pending fresh independent A5V1. No production access or deployment.

## A4R4 cancelled voice shutdown retry

- Retain the first closed-admission effective voice tick across cancelled or timed-out drains and failed/cancelled flush retries. Renew request deadlines without adding unobserved elapsed time; retain M1/M2/M3, fault policy, formula and schema.
- Add 22 deterministic synthetic regression cases for repeated interruption, connected/resumed/disconnected accounting, failed observations, transactional rollback/commit ambiguity, idempotence and same-user guild isolation.
- Local remediation only; Phase 4 remains FAIL until fresh independent A4V4. No production action, deployment or rollout.

## A4R3 disconnected voice observation time

- Freeze voice elapsed time at disconnect through replay completion; resume live accrual at RESUMED or replacement READY without adding the transport gap. Preserve sequence dedupe, M1 reconciliation and M2 shutdown outcome handling.
- Add 15 synthetic regressions including actual offline SDK callback scheduling. Original A4V2 timing probe now records 100 seconds / 5 XP on both formerly failing paths; formula and schema unchanged.
- Local remediation only; Phase 4 remains FAIL pending independent A4V3. No deployment or rollout.

## A3R2 SQLite CHECK constraint validation

- Compare legacy and migration-ledger CHECK constraints against reviewed DDL before writable readiness or recovery publication; preserve approved extension DDL checks and all four nullable-pair variants.
- Cover column/table constraints, safe SQL spelling differences, startup, migration/rehearsal, encrypted last-good backup/metadata preservation, restore and real XP writes with synthetic regressions.
- Schema version, migration definitions and stored formats are unchanged. Production is untouched; A3-M1 remains CLOSED, A3-M2 is remediated pending independent A3V2, and Phase 3 remains FAIL.

## A3R SQLite schema validation

- Use one complete column inspector and reject unsupported generated/hidden columns in schema and migration-ledger validation.
- Cover startup, copy-only migration/rehearsal, encrypted backup/restore and XP writes with synthetic regressions. Schema versions and stored formats are unchanged.
- Production is untouched; A3-M1 is remediated pending independent A3V. Phase 3 remains FAIL.

## A2R5 Music reply-deletion cleanup

- MusicController의 내부 삭제 supervisor 결과를 기존 정리 검증기로 전달해 미완료 작업이 있으면 부모의 정상 종료를 차단합니다.
- 실제 Music 경로 회귀와 Linux guardian 종료 검증을 추가했습니다. 운영 배포 없이 독립 재감사를 기다립니다.

## A2R4 nested cleanup ownership

- 내부 supervisor의 미완료 정리를 typed 오류로 전파하고 의존 리소스의 조기 종료를 막습니다.
- 필수 집합의 실패한 자식과 부분 초기화 소유권을 유지하며, 정리 완료 때만 정상 종료로 표시합니다.
- 실제 어댑터·집합 회귀와 기존 Linux guardian 통합 검증을 추가했습니다. 운영 배포는 없습니다.

## A2R3 optional resource startup

- 선택 리소스 시작 실패는 부분 정리가 확인되면 정상 필수 리소스를 유지하고 degraded 상태로 계속합니다.
- 정리가 실패하거나 기한을 넘으면 소유권을 유지한 채 시작을 실패시키며 기존 A2R2 종료 경계를 사용합니다.
- Watch/Music 자체 정리 완료 표시와 필수 롤백·선택 실패·후속 종료 회귀를 추가했습니다. 운영 배포는 없습니다.

## A2R2 bounded service termination

- Linux guardian이 한 worker의 정상 종료, process-group 강제 종료와 reap을 소유합니다.
- application/loop의 공통 종료 기한과 별도 lifecycle 작업 소유권을 추가하고, 미완료 작업·thread·resource의 소유권을 유지합니다.
- 생산 기본 기한은 20/40/70/90초이며 짧은 정책은 테스트 코드에서만 주입합니다. 강제 종료·finalizer 오류는 성공으로 기록하지 않습니다.
- 기존 Ubuntu WSL의 합성 process/systemd 회귀를 추가했습니다. 운영 배포와 A2-M2 수정은 포함하지 않습니다.

## A0R test credential isolation

- pytest 수집 전 자동 dotenv 로딩과 저장소 credential 파일 접근을 차단하고 상속된 앱 설정을 제거한다.
- 합성 canary와 별도 Python process로 두 V1 import 경로의 수집 전 격리 및 보호 없는 실패를 검증한다.

## PHASE 10B bounded full-sweep validation

- 명시적 root-owned/release-bound/최대30분 검사 모드에서 일반 기능 실패를 SOFT FAIL로 수집하고 독립 검사를 계속한다.
- Music 기능 실패 뒤 자동 retry는 막으면서 명시적 검색·정지·독립 TTS를 허용한다. 일반 운영과 기존 strict smoke 정책은 유지한다.
- DB/schema/security/identity/restart 및 지속 readiness 실패는 HARD STOP을 유지하며 새 preservation의 fsync/inventory를 확인한다.

모든 주요 변경 사항과 아키텍처 패치 노트가 이 파일에 기록됩니다.

이 문서는 [Keep a Changelog](https://keepachangelog.com/ko/1.0.0/)의 국제 포맷팅 규칙을 따르며,
버전 넘버링은 [Semantic Versioning (유의적 버전)](https://semver.org/lang/ko/) 표준 규칙인 `vX.Y.Z` 방식을 엄수합니다.

---

## [Unreleased]

### Fixed
- Watch의 YouTube API script를 defer하여 Chrome의 warm-cache 새로고침에서도 준비 콜백이 먼저 등록됩니다.
  영상 전환 중 잠시 없는 iframe metadata는 재생 확인 대기로 처리합니다. 실제 Chrome·YouTube iframe의
  실패→성공 회귀와 독립 context/TCP 단절 검증을 추가했으며, 응답 header로 client asset hash를 확인할 수 있습니다.
- Watch 새로고침·재접속은 서버의 영상·위치·재생 상태를 비동기 플레이어에 복원하고 완료 상태를 확인합니다.
  기존 참여자의 오래된 화면으로 방 상태를 덮어쓰지 않으며, 자동재생 차단·재생 미확인 시 직접 누르는
  `재생 이어가기`를 표시합니다. 연결 성공과 실제 재생 동기화 상태를 구분합니다.
- Music 일시정지 버튼은 클릭을 처리하는 시점의 actor 상태에서 한 번만 전환합니다.
  오래된 View와 지연된 화면 편집이 실제 음성의 일시정지·재개 표시를 뒤집지 않도록 합니다.
- DB health probe는 고정 SELECT-1 작업의 단계·SQLite 숫자 코드·허용된 오류 분류·연결 정리 결과만 기록합니다.
  재현된 configure-stage SQLITE_BUSY(5) 중 연결 정리가 확인된 1건만 bounded transient로 분리하며,
  15초 내 정기 probe 2회 성공을 요구합니다. 60초 내 재발·LOCKED·일반 DB 오류·정리 실패는 HARD STOP을
  유지하고 readiness 실패를 고정합니다. SQL/행/경로/원문 예외를 기록하거나 busy timeout·journal/schema를 변경하지 않습니다.
- Full-sweep credential 감시가 application과 같은 exact service-user ACL 정책을 사용하도록 정렬했습니다.
  정상 systemd read-only ACL의 mode mask를 외부 접근으로 오판하지 않으며, 다른 사용자·group/other 접근,
  writable mount·비정규 파일·symlink·잘못된 소유자는 계속 HARD STOP 처리합니다. Credential 값은 읽지 않습니다.
- 요약 제공자의 HTTP 상태·통신 실패·시간 초과를 안전한 분류로 기록합니다. Live smoke 감시는
  요약의 외부 의존성·응답 전송 실패도 정지·보존 대상으로 처리하며 원문 응답이나 credential은 기록하지 않습니다.
- 쥬크박스 화면 갱신 중 기존 버튼 처리를 유지하고, 갱신 실패 시에도 버튼 연결을 복구합니다.
  갱신이 끝나면 최신 버튼으로 전환하여 곡 추가·스킵 직후의 입력 공백을 없앱니다.
- 봇 입장 TTS가 진행 중일 때 검색 완료·곡 추가·음성 연결 갱신이 안내를 덮어쓰지 않도록 합니다.
  안내가 끝나면 대기 중인 음악을 시작하고, 재생할 곡이 없는 경우에도 다음 안내와 대기 상태로 정상 전환합니다.
  연속 안내 후에도 기존 음악의 일시정지 상태와 재생 위치를 유지합니다.
- PHASE 10 live smoke를 root marker로 명시적으로 활성화하면 첫 Music 실패에서 admission을 닫아
  guard polling 전에 재시도가 들어가지 않게 합니다. 정규 운영의 3초/8초 재시도는 유지합니다.
- Pi에서 재현된 Music download HTTP 403에 대응해 yt-dlp를 검증 후보 2026.8.19로 고정하고,
  같은 release 안의 Deno/EJS를 명시적으로 사용합니다. Runtime component 자동 다운로드는 금지합니다.
  Media 실패는 vendor stderr 대신 허용된 원인 분류와 제한된 child exit code만 기록합니다.
- Music deferred 응답의 지연 삭제를 discord.py Webhook API와 맞추고, 삭제 작업을 bounded owner로 회수합니다.
  전송 전 인자 검증 실패에는 단일 fallback을 허용하며 통신 결과가 불확실한 전송을 중복하지 않습니다.
- PHASE 10B 재시도에서 jukebox 갱신 시 새 버튼 callback까지 제거하던 순서와 immutable release의
  TTS child 실행 경로를 수정했습니다. Watch는 iframe 준비와 독립된 참여자 연결, 단독 새로고침의
  상태 복원 및 제한된 재연결을 지원합니다. 사용자 요청으로 V1 jukebox의 색상·썸네일·진행·볼륨 표시를 복원했습니다.
- 반복되는 운영 작업의 정상 시작·종료 journal 기록을 줄였습니다. 작업 metric과 제한된 이력,
  실패·취소·deadline 기록은 유지하고 DB health probe 실패에는 비밀 내용 없는 오류 코드만 남깁니다.
  readiness 기준은 유지하며 승인된63c7722를 Pi synthetic pair에서 검증했습니다. Production 전환은 별도 승인 대상입니다.

### Added
- Music 단계별 안전한 진단과 browser/SDK/child regression을 추가했습니다. 실제 writes가 있는 stopped DB의
  별도 암호화 복구본과 offline retry release 검증 도구를 준비했습니다. 운영 재시도·완료 여부는 PHASE10 보고서를 따릅니다.
- 사용자 승인에 따른 PHASE 10B 실제 DB 승격, production 첫 ready, 수동 Cloudflare 전환의 단계별
  실행 기록을 추가했습니다. Music/Watch 실제 smoke 실패로 서비스를 정지했으며 production backup/timer는
  활성화하지 않았습니다. Windows shell 전달의 LF와 private 보존 디렉터리 setgid 제거 절차를 명시했습니다.
- PHASE 10A의 수정본 synthetic 재관찰, 민감값 없는 connector route 조회, 별도 최종 config 준비와
  exact cutover/rollback 명령표를 추가했습니다. 10A 준비 완료이며10B production 전환은 미승인입니다.
- PHASE 10A에 private Bot-Data 전용 SSH key 준비와 암호화 artifact의 일반 Git push/read-back/격리 복구
  도구를 추가했습니다. V2 현재 tree의 retention과 과거 Git history 보존을 구분하며 자동 백업은 아직 활성화하지 않습니다.
- 승인된 off-host 목적지의 명시적 runtime opt-in, 원격 검증 실패 시 이전 정상 backup 유지와
  stopped-service cutover activation guard를 추가했습니다. 실제 production 전환은 별도 승인 대상입니다.
- PHASE 10A의 원본 보존 기반 production 후보 migration, 실제 암호화 backup/isolated restore 증거와
  cutover 준비 문서를 추가했습니다. 한국어 한 번 입력 setup, scoped offline preflight, production placeholder
  거부와 finite staging 관찰을 제공하며 실제 production 전환·로그인·DNS 변경은 포함하지 않습니다.
- PHASE 9의 실제 Raspberry Pi ARM64 staging 준비·격리 설치·synthetic lifecycle/복구 검증 도구와
  진행 보고서를 추가했습니다. production DB/cutover와 실제 외부 credential 사용은 포함하지 않습니다.
- Pi에서 확인한 immutable release의 전용 그룹 읽기 권한과 systemd service-exclusive credential ACL
  검증을 수정하고 regression test를 추가했습니다. 기존 immutable release와 secret 권한은 완화하지 않습니다.
- PHASE 8 배포·복구·운영 계약, 완료 보고서와 13개 staging 검토용 runbook을 추가했습니다.
  상세 검증과 PHASE 9 gate는 `docs/rebuild/phases/phase-08/phase-8-report.md`를 따릅니다.
- V2 Discord/Watch executable composition, OS-managed credential/config loader, local health/metrics,
  signal shutdown, manual operation inbox와 systemd service/timer 자산을 추가했습니다.
  실제 서비스 활성화와 ARM64 wheel 설치는 후속 staging gate에 남깁니다.
- PHASE 3 snapshot/encryption primitives에 검증된 backup archive, bounded retention,
  isolated restore/fallback, 명시적 offline promotion과 durable audit를 연결했습니다.
- V2 Operations에 exclusive deployment lock, release별 immutable code/venv manifest와
  offline wheel hash 검증, atomic activation, 두 서비스 readiness/rollback gate를 추가했습니다.
  운영 명령은 synthetic tests와 fake runner로 검증하며 실제 Pi/production 경로는 실행하지 않습니다.
- DiscordBot V2 PHASE 7 Music을 per-guild actor, bounded media/TTS cache와 FFmpeg process,
  stable paginated Discord UI, legacy-compatible checkpoint/restore로 이전했습니다.
  additive migration 5의 logical playback receipt로 count 중복을 방지하고 missing-volume 0.5와
  25개 이후 pagination CORRECT specs를 V2 경로로 해결했습니다. V1 운영 경로와 실제 DB/Pi는
  변경하지 않았습니다. 상세 증거와 후속 gate는 `docs/rebuild/phases/phase-07/phase-7-report.md`에 기록합니다.
- DiscordBot V2 PHASE 6 Watch를 독립 web runtime과 Discord loopback client로 이전했습니다.
  durable-before-invite, single responder, 세션별 순서·종료, 느린 접속자 제한, capability와
  Origin/CSRF/CSP 방어, 30초+5초 lifecycle, 관리자 메시지 정리를 synthetic 테스트로 검증했습니다.
  additive migration 4와 기존 reader/암호화 backup 호환성을 추가했으며 실제 DB·Pi·Cloudflare와
  운영 route는 변경하지 않았습니다. Music migration은 PHASE 7 사용자 지시를 기다립니다.
- DiscordBot V2 PHASE 5 Summary를 추가했습니다. message-ID capture/preload, bounded retention,
  source ACL과 privacy, 60초 전체 deadline, active 1/waiting 4, Gemini async boundary와
  기본·고급·refresh·topic pagination을 fake 기반 테스트로 검증했습니다. V1 운영 route, 실제 DB와
  Pi에는 연결하지 않았으며 Watch/Music migration은 후속 Phase에 남깁니다.
- DiscordBot V2 PHASE 4의 Engagement application과 Discord adapter를 추가했습니다. Jamo text XP,
  completed-minute voice XP/profile/ranking, master birthday CRUD와 KST daily notification을
  PHASE 3 repository와 supervised lifecycle에 연결했으며 V1 운영 경로는 변경하지 않았습니다.
- 중복 message/voice event와 daily birthday claim을 위한 additive migration 3, metadata를 포함한
  encrypted backup/restore 검증과 deterministic Engagement race/failure test를 추가했습니다.
- DiscordBot V2 PHASE 3의 typed SQLite repositories, 독립 bounded read/write execution,
  expand-only migration ledger, explicit bootstrap와 fail-closed DB validation을 추가했습니다.
- 한 시점의 snapshot과 전체 암호화 backup 검증, V2/legacy SQL restore-to-new-path,
  실제 보관 DB의 copy-only rehearsal 도구와 synthetic concurrency/failure test를 추가했습니다.
  V1 route, 원본 DB와 Pi 운영 설치에는 연결하지 않았습니다.
- DiscordBot V2 PHASE 2 platform skeleton을 `src/discordbot/`에 추가했습니다. typed immutable
  config/error/context, bounded telemetry·metrics·executor, capability health와 TaskSupervisor를
  포함하며 import만으로 DB/network/server/subprocess를 시작하지 않습니다.
- Discord와 Watch가 독립 lifecycle/capacity를 소유할 수 있는 별도 composition root와
  bounded startup/rollback/shutdown을 추가했습니다. 실제 Discord/Watch feature route와
  production service는 연결하지 않았습니다.
- domain/application/ports/adapters dependency 방향, vendor·SQLite adapter 격리, raw task와
  executor 사용 위치, fresh-process import 안전성을 검사하는 architecture test를 추가했습니다.

### Changed
- Watch Together 웹 플레이어를 어두운 전술 네트워크 콘솔과 주황색 상태 신호를
  중심으로 한 Watch Relay 테마로 개편했습니다. 기존 URL, HTTP endpoint,
  WebSocket 메시지와 재생·대기열·채팅 동작은 유지합니다.
- 데스크톱과 모바일 레이아웃을 유지하면서 연결 상태, 활성 재생 항목과 시스템
  알림의 시각적 구분을 강화하고 모션 감소 환경 설정을 지원합니다.
- 활성 문서를 제품 명세와 운영 가이드 중심으로 통합하고, 테스트 실행·데이터
  보호 안내는 README와 에이전트 규칙으로 옮겼습니다. 현재 사양과 중복되는
  시점별 리팩터링 보고서는 Git 이력으로만 보존하도록 정리했습니다.
- 커밋을 단순 파일 수가 아니라 독립적으로 검증·되돌릴 수 있는 책임 단위로
  나누고, PR에 목적·영향·테스트·롤백을 기록하도록 작업 규칙을 명확히 했습니다.
- YouTube challenge 처리에 Deno와 `yt-dlp-ejs`를 사용하고 일일 업데이트에서도
  yt-dlp와 EJS를 함께 갱신하도록 운영 의존성 정책을 변경했습니다.
- 관리자 Discord 로그는 프로젝트 WARNING 이상과 모든 ERROR를 전달하되,
  일시적 네트워크 WARNING과 60초 내 동일 메시지만 중복 억제하도록 조정했습니다.

### Documentation
- PHASE 4 계약/완료 보고서와 current ADR-019/trace/다음 Phase gate를 추가했습니다. 보관된 실제
  DB와 PHASE 0–3/baseline 문서는 변경하지 않았습니다.
- PHASE 3 데이터 계약, actual DB aggregate rehearsal 결과, 원본 hash 보존, requirement trace와
  PHASE 4 사용자 지시 gate를 추가했습니다. 역사적 baseline과 이전 Phase 문서는 보존했습니다.
- DiscordBot V2 재구축 PHASE 0의 decision closure, 승인된 ADR, F001–F045 요구사항-테스트
  trace, V1 baseline test 결과와 Raspberry Pi 측정 계획을 추가했습니다.
- V2 production target을 Raspberry Pi 5, Ubuntu Server 24.04 LTS ARM64, Ethernet/LAN의
  bot 전용 clean host로 확정했습니다. WordPress/CloudPanel과 기존 Cloudflare Tunnel/DNS는
  복원하지 않고 새 Watch tunnel과 staging acceptance baseline을 준비하도록 ADR을 갱신했습니다.
- PHASE 1에서 slash/help 공개성, Discord component와 pagination, 음악 상태·retry·autoplay,
  XP/생일, Summary ACL·timeout·capacity, Watch HTTP/WS·30초/5초 lifecycle, 손상 DB와
  concurrency/failure 계약을 test 및 trace 가능한 문서로 고정했습니다.
- PHASE 2 platform 구현 상태, 자원 상한, ADR-017, architecture/reliability 검증과 PHASE 3
  진입 gate를 재구축 문서에 기록했습니다.
- 재구축 문서를 동결된 V1 `baseline/`, 계속 갱신하는 `current/`, Phase별 역사적 산출물인
  `phases/phase-XX/`로 분리하고 내부 링크·필수 문서 구성을 검사하는 테스트를 추가했습니다.
- 현재 전체 기능의 유즈케이스, 구성요소, 상태와 데이터 흐름을 설명하는 시스템
  설계 문서를 추가했습니다.
- 음악 403의 확인된 실패 경계와 기존 동작을 보존하는 재생 엔진 단계적 교체 계획을
  기록했습니다.

### Fixed
- 최근 강제한 mweb Googlevideo URL이 일부 곡에서 768KB 이후 또는 FFmpeg의 열린
  Range 요청을 HTTP 403으로 거부하던 문제를 수정했습니다. 기본 음악 엔진은
  `web_embedded`와 `android_vr` client로 제한된 임시 cache에 완전히 받은 뒤 로컬
  FFmpeg로 재생하며, 다운로드 중 건너뛰기·부분 파일 정리·실패 cache 폐기를
  지원합니다. 기존 직접 URL 방식은 설정 기반 rollback 경로로 유지합니다.
- 음악 UI와 재생목록·즐겨찾기·대기열 관리가 존재하지 않는
  `MusicState.cancel_autoplay_task()`를 호출해 중단되던 문제를 수정하고,
  진행 중인 추천 검색만 안전하게 취소하도록 했습니다.
- Watch Together 방을 만든 뒤 아무도 입장하지 않은 경우에도 기존 30초 개설
  유예와 5초 빈 방 유예가 실제로 예약되어 세션과 초대 메시지가 정리되도록
  수정했습니다.
- Discord 재연결마다 원격 오류 로그 핸들러와 시작 알림이 중복 등록되던 문제를
  막고, 프로젝트 INFO 로그가 설정과 달리 누락되던 문제를 수정했습니다.
- 활성 음악 세션이 없을 때 이전의 정상 `music_state.json`이 남아 종료된 세션을
  다시 복원할 수 있던 문제를 수정하되, 손상된 파일은 진단용으로 보존합니다.
- 장시간 재사용한 yt-dlp 세션의 YouTube 스트림이 HTTP 403으로 거부되던 문제를
  요청별 새 세션으로 전환해 수정하고, FFmpeg 오류 전달과 최대 3회 자동 재추출을
  추가했습니다. 반복 실패는 관리자 로그와 음악 채널에 명확히 알립니다.
- 볼륨 변환 래퍼가 FFmpeg 비정상 종료를 숨겨 곡의 정상 종료로 오인하던 문제를
  원본 오디오 소스의 오류를 전달하도록 수정했습니다.
- FFmpeg 출력 EOF와 프로세스 종료 코드 확정 사이의 경합으로 비정상 종료가
  정상 종료처럼 처리되던 문제를 수정했습니다. 실패한 곡은 새 스트림으로
  자동 재시도하며, 음악 대시보드의 연속 수정 요청은 하나로 합칩니다.
- 일시적인 YouTube HTTP 403에 세 번 연속 즉시 재시도해 복구 기회를 소진하던
  문제를 수정했습니다. 첫 실패 뒤 3초, 두 번째 실패 뒤 8초를 기다리며,
  재연결 대기 중인 곡도 건너뛰기로 즉시 취소할 수 있습니다.
- YouTube가 무토큰 Google Video 스트림을 간헐적으로 HTTP 403으로 거부하는
  문제에 대응해 Deno 기반 곡별 PO Token 제공자를 추가했습니다. 토큰 생성 실패
  시 기존 추출 방식으로 폴백하며, 오래된 고정 브라우저 헤더는 제거했습니다.

### Security
- Watch Together 재생목록 입력을 실제 YouTube 영상 URL로 제한하고 닉네임·채팅
  길이를 검증하며, 영상 제목·추가자·URL을 동적 `innerHTML` 없이 렌더링하여
  브라우저 HTML 주입을 차단했습니다.

### Changed
- DB 복구와 스키마 준비가 완료된 뒤에만 FastAPI와 Discord Cog를 시작하도록
  기동 순서를 정리하고, 봇 종료 시 Uvicorn 작업도 함께 종료하도록 했습니다.
- 로그 설정이 다른 라이브러리의 핸들러를 제거하지 않고 이 봇이 만든 핸들러만
  교체하도록 변경했습니다.
- Pi 배포 문서의 광범위한 `777` 권한 안내를 스크립트 `755`, 데이터 폴더
  `700`, `.env` `600`의 최소 권한 안내로 교체했습니다.
- Pi 자동 업데이트가 허용된 서비스 재시작 뒤 상태 조회까지 `sudo`로 실행해
  성공한 재시작을 실패로 오판하고 5분마다 반복하던 문제를 수정했습니다.
- 과거 대용량·민감 Git 이력을 가져오지 않고 검증된 현재 코드만 새 공개
  `lgw323/Bot` 저장소의 `main`으로 이전했습니다.
- 최신 V2 전체 암호화 백업은 코드 이력과 독립된 비공개 `lgw323/Bot-Data`
  저장소의 `db-backup` 브랜치로 이전하고 복구와 SQLite 무결성을 확인했습니다.
- PC와 Raspberry Pi를 새 코드 저장소로 교체하고, 새 환경 검증 뒤 기존 저장소와
  구 작업 폴더를 정리했습니다.
- 리팩터링 최종 보고서를 실제 배포·저장소 이전·검증 결과에 맞게 갱신하고,
  저장소 역할은 프로젝트 문서, Pi 설정은 배포 문서, 테스트 결과는 테스트
  문서에서 관리하도록 책임을 분리했습니다.
- 암호화 DB 백업을 공개 코드 저장소에서 분리해 `DB_BACKUP_REMOTE_URL`로
  지정한 비공개 저장소의 독립 `db-backup` 브랜치만 사용하도록 변경했습니다.
- 백업 저장소 주소가 없을 때 공개 코드 원격으로 우회하지 않고 백업·무데이터
  복구를 중단하도록 안전장치와 테스트를 추가했습니다.
- pytest 전체 실행에서 운영용 SQLite DB와 SQL 백업 대신 pytest 임시 경로를 강제로 사용하도록 공통 격리 장치를 추가했습니다.
- Watch Together DB 테스트가 공통 임시 DB 격리를 명시적으로 사용하며, 테스트 초기화 중 원격 `db-backup` 브랜치에 접근하지 않도록 했습니다.
- 로컬 데이터가 없을 때 `db-backup` 브랜치에서 복구하는 동작과 원격 복구 실패 시 빈 DB 생성을 중단하는 현재 정책을 특성 테스트로 기록했습니다.
- 즐겨찾기가 Discord 사용자 기준으로 서버 간 공유되는 동작을 특성 테스트로 기록했습니다.
- 재시작 시 음성 채널, 재생 위치, 현재 곡과 대기열, 반복 모드, 자동 재생 설정을 함께 복원하는 동작을 특성 테스트로 기록했습니다.
- 사용되지 않는 음성 수신 시험판, 음성인식, 옛 YouTube 검색과 시간대 패키지를 직접 의존성에서 제거했습니다.
- 사용하지 않는 음악 JSON 경로 상수와 테스트별 `sys.path` 조작, 자체 AsyncMock 구현을 제거했습니다.
- README, 프로젝트 배경, 배포, 테스트와 에이전트 문서의 책임을 분리하고 확인되지 않은 테스트·암호화 표현을 바로잡았습니다.
- `database_manager`가 Python 전역 `sqlite3.connect`를 교체하던 부작용을 제거하고 봇 전용 연결 함수에서만 PRAGMA를 적용하도록 변경했습니다.
- DB 시작 절차를 원격 백업 조회, SQL 복구, 스키마 준비 함수로 분리하면서 기존 실행 순서와 `db-backup` 복구 정책을 유지했습니다.
- SQL 덤프를 임시 파일에서 생성·검증한 뒤 원자적으로 교체하여 암호화 키 누락이나 생성 실패 시 마지막 정상 백업을 보존하도록 변경했습니다.
- SQL 덤프의 작은따옴표를 Python 문자열로 잘못 해석해 음악 제목이 바뀌던 문제를 수정하고 암호화 백업·복구 왕복 테스트를 보강했습니다.
- Pi 자동 업데이트에서 일반 패키지와 `discord.py`의 무조건적인 최신화를 제거하고, 코드 변경 시 필요한 의존성 설치와 일일 `yt-dlp` 최신화를 분리했습니다.
- 자동 업데이트 실패 시 서비스 재시작을 중단하고 다음 cron 재시도 표식을 남기며, 새 코드 재시작 실패 시 직전 커밋으로 한 번 복구하도록 변경했습니다.
- 음악 재시작 상태의 JSON 직렬화·원자적 파일 저장과 Discord 세션 복원을 각각 전용 모듈로 분리하면서 기존 상태 형식과 복원 순서를 유지했습니다.
- 음악 상태 저장 실패 시 마지막 정상 스냅샷을 보존하고, 손상된 JSON은 자동 삭제하지 않도록 테스트를 추가했습니다.
- 음악 상태 종료 시 재생·자동재생·UI 작업을 취소 완료까지 기다리고 Cog 종료 중 새 UI 작업을 만들지 않도록 수명주기를 정리했습니다.
- 요약 메시지 정리 반복 작업을 객체 생성자가 아닌 Cog 로드·언로드 수명주기에 맞춰 시작하고 종료하도록 변경했습니다.
- 내부 미정리 coroutine 경고를 오류로 처리하는 테스트 검증 절차를 문서화했습니다.
- 원격 SQL 백업이 손상된 경우 운영 DB를 바로 덮어쓰지 않고 복구를 중단하도록 임시 DB 검증 절차를 추가했습니다.
- 암호화 키가 없거나 기존 백업과 맞지 않을 때 암호문을 정상 데이터처럼 복구하지 않고 실행을 중단하도록 변경했습니다.
- Pi 자동 백업에서 SQL 생성·로컬 보관·원격 업로드 중 하나라도 실패하면 성공으로 처리하지 않고 오류 로그와 실패 종료 상태를 남기도록 변경했습니다.
- 재생 상태와 자동 업데이트 임시 표식 등 실행 중 생성되는 파일을 Git 추적 대상에서 제외했습니다.
- 이번 리팩터링의 목적, 변경 내용, 검증 결과와 남은 판단 사항을 비개발자용 최종 보고서로 정리했습니다.
- SQL 원문 전체를 버전이 표시된 Fernet 봉투로 암호화하여 사용자·서버 ID, 생일, 세션과 음악 정보를 모두 보호하고 기존 필드 암호화 SQL 복구 호환성을 유지했습니다.
- Watch Together 세션 생성 시 개인 로그 채널에 최고관리자 전용 강제 종료 버튼을 표시하고, 종료 시 접속자·초대 메시지·DB 대기열을 함께 정리하도록 했습니다.
- 봇 재시작 뒤 접속자가 없는 Watch Together 잔여 세션을 한 번 정리하도록 했습니다.
- 지원이 종료된 `google-generativeai`를 `google-genai 2.14.0`으로 이전하고 비동기 클라이언트 종료까지 Cog 수명주기에 연결했습니다.
- 기존 HTTP 통신용 `httpx 0.28.1` 이상과 최신 FastAPI 테스트 전송용 `httpx2 2.9.1` 이상을 구분해 명시하고 Watch Together 테스트의 이전 호환 경고를 제거했습니다.
- 새 코드가 정상 기동한 뒤 사용 종료 패키지를 Pi 환경에서 정리하도록 자동 업데이트 절차를 보강했습니다.

---

## [v1.3.6] - 2026-07-15

### Fixed
- 네트워크 일시 단절 및 웹소켓 비정상 종료(ConnectionClosed 1006, WSServerHandshakeError 520 등) 시 디스코드 로그 채널로 전송되는 일시적인 네트워크 오류 및 트레이스백을 필터링하여 스팸 알림을 방지했습니다.
- 음성 채널이 비정상적으로 끊겼을 때 대기열이 즉시 초기화되며 봇이 퇴장하던 레이스 컨디션을 해결하기 위해, 재생 위치(`seek_time`)를 임시 저장하고 듣던 곡을 재배치한 뒤 8초간 재연결을 기다리는 유예 대기 및 복구 로직을 구현했습니다.
- 재생 루프(`play_song_loop`) 내에서 연결 실패 시 쿨다운 없이 연속으로 재생을 시도해 3회 연속 실패로 대기열이 지워지던 문제를 보완하기 위해, 음성 채널 재연결 완료 시까지 루프를 대기시키고 실패 시 대기열 복구 후 5초간 양보하는 재시도 제어 장치를 도입했습니다.

---

## [v1.3.5] - 2026-07-02

### Changed
- `/내정보` 슬래시 명령어에 `user` 옵션을 도입하여 최고관리자(`MASTER_USER_ID`)는 다른 유저의 프로필을 몰래 열람할 수 있도록 개선하고, 일반 유저가 사용할 경우 인자를 조용히 무시하여 본인의 카드만 보여주는 스텔스 권한 분리 방식을 적용했습니다.

---

## [v1.3.4] - 2026-06-27

### Added
- 워치 투게더 웹 플레이어 내 우측 사이드바에 실시간 간이 채팅 영역을 새롭게 구현했습니다.
- 실시간으로 시청방에 참여 중인 유저들의 닉네임을 상단 배지 형태로 보여주는 접속자 목록 기능을 추가했습니다.
- 대기열의 유튜브 영상이 끝났을 때 자동으로 다음 영상으로 전환해 재생하는 동시 자동 재생(Auto-Play) 메커니즘을 추가했습니다.
- 대기열에 나열되는 각 비디오 항목 왼쪽에 작은 유튜브 고화질 썸네일 노출 영역을 도입하여 시각적 직관성을 향상했습니다.
- 디스코드 `/시청` 임베드 메시지 하단에 브라우저를 즉시 호출하는 `🎬 시청방 바로 입장` 링크 버튼을 추가하여 불필요한 단계를 줄였습니다.

### Changed
- 대기열 동영상 추가 입력창에서 주소를 적고 마우스 클릭 없이 `Enter` 키 입력만으로도 비디오가 대기열에 즉시 추가되도록 동작 방식을 개선했습니다.
- 접속 시 닉네임을 묻는 번거로운 모달이나 팝업 입력창을 완전히 제거하고, 무작위 이름(`유저_XXX`)으로 즉시 입장 처리하여 유저 조작 단계를 제로(0)로 단순화했습니다.
- 사용자가 비디오 재생 상태를 조절(재생, 일시정지, 탐색)하거나 유저가 가입/퇴장할 때 발생하는 동기화 메시지를 채팅 로그 스트림에 `[시스템]` 알림으로 띄워 타임라인 파악이 용이하도록 조정했습니다.
- 창 크기에 따라 플레이어 크기가 지나치게 축소되는 현상을 방지하기 위해 사이드바 가로 너비를 `380px`로 영구 고정하고 플레이어 공간을 최대화하였으며, 긴 제목 발생 시 말줄임표(`...`)로 강제 한 줄 고정 처리했습니다.

---

## [v1.3.3] - 2026-06-22

### Fixed
- yt-dlp가 스트리밍 URL 추출 시 사용한 HTTP 헤더(User-Agent 등)를 FFmpeg 실행 인자(`-headers`)에 전달하여 YouTube 측의 403 Forbidden 차단 및 오디오 재생 조기 종료 현상을 완전히 방지했습니다.
- `-ss` 옵션을 재생 시점(`seek_time > 0`)일 때만 사용하도록 조절하여 0초 개시 시 발생하던 미디어 컨테이너 및 프로토콜 매핑 에러를 해소했습니다.

---

## [v1.3.2] - 2026-06-21

### Added
- 동시 시청(Watch Together) 세션 생성 후 사용자들이 첫 접속을 할 수 있도록 최초 30초 동안 빈 방 상태 소멸을 방지하는 유예 대기 기능을 도입했습니다.
- 동시 시청 세션이 최종 파기(자가 소멸)되는 시점에, 봇이 디스코드 채널에 등록해둔 초대 링크 임베드 메시지를 자동으로 삭제(ephemeral 비공개 메시지인 경우는 예외 처리)하여 채널 대화 환경을 청결하게 유지하는 UX 개선 사항을 추가했습니다.

### Changed
- SQLite3 데이터베이스의 하위 호환성을 보장하기 위해 `watch_sessions` 테이블 초기화(`init_db`) 시 기존 DB 인스턴스에 `channel_id` 및 `message_id` 컬럼이 누락되어 있을 경우, 동적으로 추가(ALTER TABLE)하도록 마이그레이션 모듈을 보완했습니다.
- FastAPI 중계 서버에서 디스코드 봇 API에 직접 비동기 통신을 시도할 수 있도록 `main_bot.py` 기동 단계에서 봇 인스턴스를 웹서버 전역 상태(`app.state.bot`)로 바인딩하여 제어권을 일원화했습니다.
- 단위 테스트 코드 실행 시 30초 유예 대기로 인해 테스트 수행이 심각하게 지연되는 버그를 제거하기 위해, `self_destruct_session` 매개변수에 `ignore_grace` 옵션을 탑재하고 단위 테스트 시 이를 활성화하여 검증하도록 `tests/test_watch_together.py`를 리팩토링했습니다.

---

## [v1.3.1] - 2026-06-21

### Added
- 사용자가 웹 브라우저를 모두 닫거나 퇴장한 후 5초 뒤 세션과 플레이리스트 데이터를 완전히 자동 파기하는 5초 유예식 세션 자동 소멸(Self-Destruct) 메커니즘을 추가했습니다.
- 음악 채널 대시보드 UI에 모달창으로 노래를 검색하는 **`🔎 노래 검색`** 버튼을 추가했습니다.
- 라즈베리파이 OS 설치 및 데몬/크론 백업 설정을 일원화하여 관리하기 위해 통합 배포 가이드 문서인 **`docs/deployment-guide.md`**를 신규 탑재했습니다.

### Changed
- 라즈베리파이 SD 카드 보호 및 성능 최적화를 위해 SQLite 데이터베이스 연결 시 WAL(Write-Ahead Logging) 저널 모드, NORMAL 동기화, MEMORY 임시 저장소, 2MB 페이지 캐시를 일괄 강제 활성화하도록 개선했습니다. (단, WAL 설정은 읽기/쓰기 락 경합 방지를 위해 초기 부팅 시 최초 1회만 단독 실행하도록 제한)
- 음악 대시보드 UI에 임시 추가 및 검증했던 유틸리티 버튼들(**`📝 요약`**, **`👤 내 정보`**, **`🏆 랭킹`**, **`🎂 생일 목록`**, **`🎬 시청방`**)은 대시보드의 과도한 복잡성을 완화하고 음악 채널 자동 청소 프로세스와의 충돌을 방지하기 위해 **완전히 롤백(제거)하고 기존 슬래시 명령어 환경으로 단일화**하도록 변경했습니다.
- 대시보드의 5행 버튼 제한으로 인해 기존에 2개로 줄였던 인기 곡(Top Songs) 슬롯 배치를 원래 스펙인 **최대 3개(1위~3위)**로 다시 원복했습니다.
- 다른 서버에서의 독립적인 테스트 환경 구축 및 편의성을 제공하기 위해 기존의 슬래시 명령어들을 제거하지 않고 대시보드 버튼과 완벽하게 병행 작동하도록 구조를 존속했습니다.
- 봇 내 세부 기술 문서들의 네이밍 스타일을 표준화 및 리눅스 환경 친화적으로 정돈하기 위해 모두 소문자 케밥 케이스(`kebab-case`) 스타일로 전면 리네임 및 교정했습니다.
  - `docs/TEST_GUIDE.md` ➡️ `docs/test-guide.md` (동시에 테스트 50개 기준 및 시청방 검증 가이드 동기화)
  - `docs/project_context.md` ➡️ `docs/project-context.md` (동시에 SQLite 최적화 규칙 및 대시보드 UI 배치 원칙 반영)
- `.gitignore` 설정을 파이썬 표준 라이브러리 및 배포/빌드 임시 파일, IDE/OS 시스템 찌꺼기, 데이터베이스 관련 트랜잭션 파일(`*-wal`, `*-shm`) 등의 제외 범주를 세분화하여 가독성 높게 전면 리팩토링했습니다.

### Removed
- 문서 통폐합 및 일원화 관리를 위해 내용이 중복되던 기존의 `docs/server_setup.md` 파일을 프로젝트에서 안전하게 삭제했습니다.
- 리네임 이전의 깃 추적 중복을 배제하기 위해 구 가이드 파일명(`docs/TEST_GUIDE.md`, `docs/project_context.md`)을 완전히 추적 취소 및 삭제 정리했습니다.
- 기존 `.gitignore` 파일에 잘못 등록되어 배포 설명 가이드가 깃 추적에서 누락되도록 방해하던 `pi5_ubuntu_setup_guide.md` 예외 필터를 지워 정상 추적되도록 복구했습니다.

## [v1.3.0] - 2026-06-20

### Added
- 외부 브라우저용 실시간 유튜브 동시 시청(Watch Together) 시스템을 새롭게 구현했습니다.
- FastAPI 비동기 웹서버 및 WebSocket을 활용한 실시간 상태 동기화 중계 모듈(`cogs/watch_together/watch_server.py`)을 탑재했습니다.
- 디스코드 슬래시 명령어 `/시청`을 통한 UUID 기반 방 세션 개설 및 웰컴 링크 임베드 전송 기능을 구현했습니다.
- YouTube IFrame API와 웹소켓 양방향 통신을 조립한 모던 Glassmorphism UI 스타일의 전용 웹 플레이어 화면(`templates/player.html`)을 추가했습니다.

### Changed
- 로컬 윈도우/리눅스 개발 편의성을 극대화하기 위해 파이썬 가상환경(`.venv` 및 `bot_env`) 생성, 패키지 설치 및 실행 절차에 대한 가이드라인을 `README.md` 및 `project_context.md`에 공식 추가했습니다.

### Removed
- 데이터베이스 최적화의 후속 작업으로 `database_manager.py` 내에 임시로 놔두었던 레거시 생일 데이터 마이그레이션 및 birthdays 테이블 파기 로직 코드를 완전히 지우고 최적화했습니다.

---

## [v1.2.2] - 2026-06-07

### Refactored
- 데이터베이스 최적화를 위해 `birthdays` 테이블을 `users` 테이블로 단일화(병합)하는 자동 마이그레이션 로직을 도입했습니다.
- 과거 JSON 파일 시절에 사용되었으나 현재는 불필요해진 레거시 마이그레이션 함수(`migrate_json_to_db`)와 상수들을 일괄 제거하여 파일 용량을 크게 줄이고 시스템 무결성 테스트 항목을 현행화했습니다.

---

## [v1.2.1] - 2026-06-07

### Fixed
- 검색어(텍스트)로 노래를 추가할 때 상위 3개 검색 결과 중 국가 제한이나 비공개 등으로 재생 불가능한 영상이 하나라도 포함되어 있으면 유튜브 검색 추출 프로세스 전체가 중단되어 에러를 발생시키는 버그를 수정했습니다. (`yt-dlp`의 `ignoreerrors` 옵션 활성화 및 유효 결과 필터링 도입)

---

## [v1.2.0] - 2026-06-06

### Added
- 사용자의 생일을 기록하고, 매일 오전 9시 정각에 요약 채널을 통해 `@everyone` 멘션과 함께 생일을 축하해 주는 **생일 관리 시스템**을 추가했습니다.
- 데이터베이스에 `birthdays` 테이블을 새롭게 추가하였으며, 관리자 전용 커맨드(`/생일등록`, `/생일삭제`) 및 공개 커맨드(`/생일목록`)를 탑재했습니다.

### Changed
- 최고 관리자가 음성 채널에 있지 않은 상태로 노래를 강제로 추가할 경우, 봇의 인터페이스에 표기되는 요청자의 명의가 최고 관리자가 아닌 **봇(Bot)**으로 노출되도록 렌더링 방식을 변경하여 **자동 재생 연출**을 강화했습니다.

### Fixed
- 테스트 환경(`pytest`)에서 봇 구동 시 내부적으로 호출되는 `subprocess.run` 함수의 모의 객체(Mock) 반환값이 누락되어 테스트가 실패하던 버그를 수정하여 테스트 신뢰성을 복구했습니다.

---

## [v1.1.1] - 2026-05-17

### Fixed
- 유튜브 뮤직 프리미엄 전용 음원이나 비공개/삭제 처리된 영상을 재생하려 할 때 발생하는 `yt-dlp` 오류를 세분화하여, 사용자에게 직관적인 경고 메시지를 안내하고 불필요한 서버 오류 로그 생성을 억제하도록 예외 처리 구조를 개선했습니다.

## [v1.1.0] - 2026-04-19

### Changed
- 데이터베이스 덤프 백업 대상을 `main` 브랜치에서 분리하여, 단일 커밋 강제 덮어쓰기 방식으로 구동되는 `db-backup` 독립 브랜치 전용으로 전환했습니다. (저장소 용량 기하급수적 팽창 문제 완벽 해결 방어)

### Added
- 라즈베리파이 내부 오프라인 환경(`data/archives/`)에 최대 7일간 유지되는 로컬 롤백 타임머신을 구축했습니다.
- 시스템 완전 소실 후 첫 기동 시, 관리자의 개입 없이 원격 `db-backup` 브랜치에서 덤프 파일을 백그라운드로 즉각 다운로드(fetch)해 스스로 복구하는 **Zero-Touch Auto Recovery 시스템**을 탑재했습니다.

### Fixed
- 네트워크 통신 단절 시 봇이 빈(Empty) DB를 무단 생성한 뒤 빈 깡통을 깃허브에 밀어버려 백업본이 파괴되는 **Data Loss Loop 취약점**을 막기 위해, 통신 실패 시 `sys.exit()`으로 봇을 강제 셧다운 하도록 논리 구조를 개편했습니다.
- 생성된 덤프 파일 용량이 너무 작을 경우(1KB 미만) 깃허브 업로드를 원천 차단하는 이중 데이터 무결성 안전장치를 도입했습니다.
- 자동 덤프 임시 작업 경로를 고정 문자열(`/tmp/bot_db_backup`) 방식에서 운영체제가 보증하는 무작위성 폴더 발급(`mktemp -d`) 방식으로 변경하여 찌꺼기 파일에 의한 쓰기 충돌 버그 환경을 배제시켰습니다.

### Security
- 봇의 데이터 복구 동작 수행 중, 발생할 수 있는 메인 브랜치의 **Git Index(Staging 영역) 오염(Pollution)**사태로 인해 사용자의 암호화 정보가 엉뚱한 브랜치에 노출될 수 있는 치명적 엣지 케이스를 막기 위해, 파일 복원 방식 로직을 일차원적인 `git checkout`에서 `git show` 기반의 데이터 스트림 추출 방식으로 대폭 강화했습니다.

## A6R1 - Watch terminal media lifecycle (2026-10-02)

- Release the owned iframe on terminal closure, including delayed initialization and
  session_closed delivery; cancel playback/reconnect work and reject late playback callbacks.
- Preserve transient reconnect and unrelated rooms. Local synthetic validation only;
  Phase 6 stays FAIL pending independent A6V1. No production deployment.

## 2026-10-04 - A9 local preparation only

- Add a bounded fake-only workload/measurement/abort-cleanup harness and temporary
  target guards, with brief Windows tests and an UNAPPROVED review example.
- No runtime behavior, service configuration or approved SLO changes. A9 stays
  BLOCKED; see docs/rebuild/final-audit/a9-local-preparation-report.md.


## A9 local candidate measurement preparation (2026-10-04)

- Connect the bounded local harness to synthetic SQLite and candidate engagement paths; retain real latency/failure samples and a source/config/dependency/coverage manifest. No runtime implementation change; A9 remains BLOCKED. See `docs/rebuild/final-audit/a9-candidate-local-report.md`.


## A9-LOCAL-M1 local identity remediation (2026-10-04)

- Bind the candidate measurement packet to verified frozen source in a fresh interpreter; reject stale imports/pycache, capture drift and saved-manifest drift. Add worker failure/cancellation/reaping checks without changing runtime application code.
- Remediated pending independent verification, not CLOSED; A9 remains BLOCKED B1/B2/B3/D1. See `docs/rebuild/final-audit/a9-local-m1-remediation-report.md`. Historical audit and full-suite failures remain preserved.


## A9-LOCAL-M2 local receipt integrity remediation (2026-10-04)

- Require complete receipt checksum, protocol entrypoint provenance, canonical unique
  module/source binding and fail-closed schema checks at worker return and saved reuse.
  Raw saved JSON rejects duplicate keys. Preserve M1 fresh-worker execution and cleanup.
- Exact missing-adapter RED reproduced; current-source attack and focused regressions
  pass. Local integrity only, not authentication against a writer replacing all records.
- [Report](https://github.com/lgw323/Bot/blob/bf13912ca2cea1761fd2db5abf6bd28b3bff6b0d/docs/rebuild/final-audit/a9-local-m2-remediation-report.md): remediated pending
  independent review, NOT CLOSED; historical FAIL retained. Runtime A9 remains BLOCKED.


## A9 local measurement independent closure (2026-10-04)

- A9-LOCAL-M2 independently CLOSED; M1 closure retained. Preserve prior FAIL and
  pending-review entries as history. Runtime A9 remains BLOCKED B1/B2/B3/D1.
- Independent126 focused +20 saved-reader checks, both attacks1/1 and docs2/2 PASS.
  Four dependency mismatches and known inventory/Deno failures remain.
- [Finalization](https://github.com/lgw323/Bot/blob/bf13912ca2cea1761fd2db5abf6bd28b3bff6b0d/docs/rebuild/final-audit/a9-local-measurement-finalization.md) records
  scoped local commit ownership. Manifests retain their historical pre-commit HEAD;
  no measurement was regenerated and no next microphase or push was started.

## A9-BT1 isolated backup destination (independent review pending)

- Carry one validated, environment-bound destination through configuration, publication, readback and download. Preserve explicit production opt-in and local-only null; reject staging-to-production selections and duplicate config keys.
- Add an exact source-reviewed isolated-recipient allowlist, empty pending a distinct approved private repository; preserve SSH, archive, retention, restore and deadline protections.
- Local synthetic validation only. Runtime A9 remains BLOCKED B1/B2/B3/D1; changed runtime bytes require a new reviewed candidate identity before any execution.

## 2026-10-18 — DB readiness recovery

- Continue bounded health sampling after an isolated fixed-read deadline only after actual safe reader drain; require two fresh successes to recover. Pending BUSY and terminal/late cleanup failures remain hard. No business-write retry, schema or Music checkpoint change.
- Validation: focused probe, telemetry, runtime and temporary SQLite regressions; original production timeout cause remains unknown.

## 2026-10-18 — Discord operational notifications

- Add optional, independently configured connected/start and warning/error notifications with safe summaries, bounded delivery, stable nonce and optional-worker isolation. The main config stays compatible with rollback.
- Validation: offline fake-Discord and production-configuration regressions. No live delivery is inferred from these tests; Watch forwarding and the old update/restart panel remain outside this change.

## 2026-10-18 — Credential inspection

- Discover credential source paths from actual unit/drop-in bindings instead of guessed filenames; distinguish unreadable metadata from absence.
- Validation across the three fixes: 134 focused offline tests plus 6 production-configuration tests passed. Full-suite and deferred live campaigns were not run for this scoped remediation.

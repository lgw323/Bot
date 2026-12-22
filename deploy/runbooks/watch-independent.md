# WATCH RELAY 전환과 복귀

2026-12-16 22시 36분 48초 KST에 Raspberry Pi 5에서 Watch를 독립 전환했다. 다음 변경은 [승인 배포기 절차](approved-operators.md)와 별도 실행 승인을 따른다.

| 최초 전환 당시 구분 | 확인값 |
|---|---|
| 소스 | `e30b95b4183f814a877120bf216361c9ed3b7beb` |
| Watch | `watch-83ad12a40e3a3ab515adaefe59ee4e0b0e22d4a6a082c20d5781598e395837ea` |
| Bot과 고정 Python 복귀판 | `r-a7efc6f413b614b7-87117c98238f8c1f` |
| 전환 유닛 SHA-256 | `037af58da1952fd43a49b51b30d3493a67732da868621478e31a4057d9f5ed16` |

2026-12-22에 서버별 한도를 반영한 Watch로 교체하고 위 최초 C# 설치본을 직전 복귀 압축본으로 검증했다. 이후에는 install과 rollback을 사용한다. 최초 bootstrap을 반복하지 않는다. 현행 값은 `/opt/watch-relay/active.json`의 current와 previous, 실제 실행 파일 지문과 9011의 응답으로 확인한다. 9010은 기존 Bot의 릴리스와 대조한다. 최초 전환 당시 Python 복귀판은 기존 Bot 릴리스 안의 검증한 코드와 가상환경을 공유한다. 최초 전환 당시에는 별도 C# 압축본이 없어 다음 정상 C# 설치까지 Python 복귀판을 보존했다. 같은 버전의 재포장으로 대체하지 않는다.

### 종료 후 복구 도구 개정

아래 지문은 승인한 설치 도구의 LF 바이트 기준이다. C# Watch 릴리스와 Bot 버전은 이 수정으로 바뀌지 않는다.

| 파일 | 기존 SHA-256 | 수정 SHA-256 |
|---|---|---|
| `tools/watch-transition.service` | `037af58da1952fd43a49b51b30d3493a67732da868621478e31a4057d9f5ed16` | `b62673bd65ef1ffe0fd5a3c5fc69f6ea3f6f9493999c01168cce7ba362ad4c2b` |
| `tools/watch_slot.py` | `c5dfaabd3eaf6e10731f434db535905344f500f206522766de40804e0dbca590` | `c442b52e7be2d979d18fb446ad7a13f517f2aedcf1ed5d5702c749d0452e51af` |

최초 운영 전환에서 본 작업은 성공했지만 systemd 255의 보호된 종료 환경에서 기존 자격증명 디렉터리가 사라졌다. 이전 전환기는 미완료 거래가 있는지 확인하기 전에 키부터 읽어 FileNotFoundError로 종료됐다. 사용자 유닛 시험은 전용 진입점에서 Slots.recover를 직접 호출하므로 이 실패를 검출하지 못했다.

수정한 ExecStopPost는 systemd-run으로 일회성 작업을 요청한다. ConditionPathExists가 미완료 영수증이 없는 실행을 거른다. 실제 복구 작업은 본 작업과 같은 보호 설정으로 control_key를 LoadCredential에서 새로 받는다. 같은 순서로 두 잠금을 획득하고 pending.json을 다시 확인한 뒤에만 키와 설정을 읽는다. 성공은 복구 작업이 끝날 때까지 기다려 판정한다. 거래가 사라진 중복 호출은 아무것도 바꾸지 않는다.

## 승인 전 확인

1. 정식 원본의 [서버 빌드](../../watch-server/README.md)와 잠금 복원을 확인한다. 고정 SDK에서 `dotnet publish -c Release -r linux-arm64 --self-contained true -p:UseAppHost=true -o <새 폴더>`로 게시하고 `python -IB deploy/tools/watch_slot.py pack <새 폴더> <새 tar.gz>`로 묶는다. 전체 소스·HTML·잠금 지문, 설치 ID와 전송 파일 SHA-256을 보관한다. 승인 지문은 전송 경로와 독립적으로 대조한다. 전송 압축본은 설치본 외부의 임시 작업용으로만 사용한다.
2. `python -IB deploy/tools/build_operator_assets.py --with-watch --output <새 검토 폴더>`로 17개 파일을 검증한다. 수동·예약 경로, PC 진입점, 기존 설치 도구의 실제 바이트와 승인된 이전 번들, 이전판 복귀 지문을 대조한다. 이미 운영 중인 백업 도구는 검증만 한다. 스키마 5와 기존 암호화 백업 형식·보존 정책을 유지한다. 생성 후 6시간 미만인 검증된 latest.json, 원격 확인과 별도 복원 성공이 필요하다. 표시 파일만으로 복원을 입증할 수 없다.
3. `watch-web.service`와 `discord-bot.service`의 ID, PID, 활성 상태와 재시작 횟수, 제어기 작업 이력, Watch 방·초대 정리 상태를 확인한다. 5분당 시작 3회의 제한에서 후보 기동과 정상판 복귀 여유를 확보한다. 시간대가 겹치면 미룬다. 같은 시간에 수동 재시작, 공동 배포나 다른 차단 작업을 시작하지 않는다. 미완료 요청·백업·승격이 있으면 먼저 원인을 확인한다. 잠금 파일을 지우지 않는다.

## 설치가 승인된 경우

1. 업데이트·수동 타이머의 원래 상태를 기록하고 기존 유지보수 절차로 진입을 막는다. 실행 중인 작업이 끝났는지 확인한다. controller.lock → operations.lock 순서로 설치 작업을 보호한다. 공동 승인 관리자와 작업자, 핀, 두 `99-watch-admission.conf`를 먼저 연계한다. 수동 inbox 조건을 덮어쓰지 않는다. 두 ExecCondition과 고정 릴리스 또는 CLI를 `promote_approved_fix.py verify-entry`로 검증한다. 이전 공동 명령을 직접 실행하지 않는다.
2. 전용 루트 `/opt/watch-relay`는 root:discordbot 2750, watch_slot.py는 0550, 영수증·복구 압축본은 0640이다. 릴리스 폴더 0750, 실행 파일 0550, 일반 파일 0440으로 유지한다. 디렉터리의 setgid로 하위 파일이 서비스 그룹을 상속해야 한다. 운영 서비스는 읽기·실행만 가능해야 한다. 여기에 운영 데이터나 인증 파일을 복사하지 않는다.
3. `watch-web.service.d/99-watch-relay.conf`와 `systemd/watch-transition.service`를 각각 systemd의 Watch 드롭인과 수동 일회성 서비스로 설치한다. 기존 User, Group, WorkingDirectory, 두 LoadCredential, 9000·9001·9011 포트, 내부 서명과 공개 경로를 보존한다. systemd의 유닛 정의만 다시 읽고 기존 두 서비스는 재시작하지 않는다. Watch의 다음 실행 명령과 현재 PID를 대조한다. 일회성 전환기는 root와 discordbot 그룹으로 실행하며 SQLite는 discordbot의 유효 UID로만 연다. DB 소유권이 다르거나 읽기·쓰기 권한, 백업 표시 파일 접근, 잠금 경로, 원본 Python manifest 또는 원본 소스 지문이 다르면 중지한다.
4. 설치용 잠금을 반납한 뒤 전환기 자체가 같은 순서로 두 잠금을 획득한다. root 소유 0600의 일회용 `/opt/watch-relay/request.env`에 아래 형식 중 하나만 둔다. 값은 사전 검증한 ID와 지문, 공백 없는 절대 경로로 제한한다. 비밀은 systemd LoadCredential에서만 읽는다. 운영자 확인 뒤 `systemctl start watch-transition.service`를 한 번 실행한다. 요청 파일은 완료 후 재사용하지 않는다. 서비스는 부팅·주기 실행 대상으로 등록하지 않는다.

```ini
WATCH_ARGS=bootstrap --bot <Bot-ID> --current <Python-ID> --archive <검증한-파일> --sha256 <전송-SHA256> --verified-marker-sha256 <백업표시-SHA256>
WATCH_ARGS=install --bot <Bot-ID> --current <현재-Watch-ID> --archive <검증한-파일> --sha256 <전송-SHA256> --verified-marker-sha256 <백업표시-SHA256>
WATCH_ARGS=rollback --bot <Bot-ID> --current <현재-Watch-ID> --verified-marker-sha256 <백업표시-SHA256>
WATCH_ARGS=recover --bot <Bot-ID>
```

## 전환 중 보장과 중단 기준

- 최초 bootstrap은 승인된 구 Python에서만 사용한다. 통신 오류에서 자동 선택되지 않는다. 소스 3개의 지문과 실제 임대를 대조한다. 후보 해제와 검증 후 pending.json을 fsync한다. SQLite BEGIN IMMEDIATE 안에서 방·목록·미종료 또는 미정리 초대가 하나라도 있으면 변경 없이 거부한다. 비어 있으면 기존 소유자의 lease만 정상 반납 값 0으로 바꾸고 즉시 커밋한다. 제어기에서 방·목록·초대를 삭제하거나 변경하지 않는다. DB 잠금을 유지한 채 서비스를 멈추지 않는다.
- 구 Python은 생성과 heartbeat가 각 쓰기 트랜잭션 안에서 epoch와 임대를 확인한다. 생성이 먼저 확정되면 잔여 행이 전환을 막는다. 임대 반납이 먼저면 처리 중이던 생성도 확정할 수 없다. 기존 방은 참여자 유무와 관계없이 보호한다. 전환 중 재시작이 시도되면 준비 단계의 구 Python 실행을 거부한다. 재접속과 대기열도 방의 정상 종료 전에는 인계하지 않는다.
- 이후 C# 또는 차단 지원 Python은 서명된 drain_status와 drain으로 신규 생성만 막는다. 기존 수동 차단을 임의로 해제하지 않는다. 차단 지원 후보는 WATCH_DRAIN=1로 시작한다. 양쪽 소유권을 겹치지 않게 하고 정지 후 잔여 행을 다시 검사한다. 새 프로세스의 live/ready, 공개 ready, metrics, 서명 cleanup, Bot ID와 PID가 맞아야 active.json을 확정한다. 이후 차단을 풀고 설치본 하나와 직전 복귀 압축본 최대 하나만 남긴다. 운영 중 시험 초대를 차단 예외로 만들지 않는다.
- 최초 정상판 복귀는 기존 Bot 릴리스의 동일 Python과 가상환경을 사용한다. 이 Python은 시작 즉시 개설이 가능하므로 되돌아오는 중 새 방이 생기면 기동 완료를 확인하고 방을 보호한다. Python이 현재판 또는 복귀판이면 Bot 버전 교체를 막는다. 복귀 후 다시 C#으로 가려면 승인한 패키지와 bootstrap을 다시 사용한다. 두 번째 정상 C# 버전이 생기면 이후 복귀 대상은 직전 C# 압축본이다. 임의로 두 번째 버전을 만들어 보호를 해제하지 않는다.
- Bot 업데이트를 재개하려면 별도 C# 설치본과 복구본을 먼저 검증하고 승인된 분리 CLI로 최초 Bot 단독 승격을 수행한다. 이전 Bot CLI로 되돌리면 수동·예약 진입을 계속 차단한다. 보류 중인 수동 요청은 받지 않은 것으로 간주하거나 자동 삭제하지 않는다. 기존 무중단 백업은 별도 유지한다.

## 장애와 수동 복구

실행 중 포착한 실패는 전환기 안에서 복구한다. 프로세스가 비정상 종료돼 거래가 남으면 종료 후 별도 작업이 한 차례 정리를 시도한다. 시작 제한, 권한, 잠금 경합이나 복구 실패를 무시하지 않는다. 원래 실패한 전환의 종료 코드는 유지된다.

- `systemctl show watch-transition.service -p Result -p ExecMainStatus -p ExecStopPost`로 본 작업과 후처리를 구분한다. 전환 유닛 로그와 `journalctl -t watch-reconcile`에서 자격증명 제공 실패, 키 누락·읽기 오류, 잠금 경합을 확인한다. 자격증명 값이나 원문 요청은 기록하지 않는다.
- 키 소스가 사라지면 systemd가 복구 프로세스를 시작하기 전에 거부할 수 있다. 이 경우 종료 작업의 결과와 해당 일회성 유닛의 credentials 단계 오류를 함께 확인한다. 실행 중 키를 읽지 못하면 전환기가 고정 메시지로 실패한다. 영수증과 차단 상태를 보존하고 권한과 정상 공급 경로를 복원한다. 임시 키 파일과 환경변수 우회는 금지한다.
- 본 작업과 후처리가 모두 종료된 후 영수증, 임대와 실제 상태를 대조한다. 이미 정상 확정돼 미완료 거래가 없으면 다시 전환하지 않는다. 차단 상태는 서명된 drain_status로 확인한다. 미완료 거래는 원인을 해소한 후 승인을 받아 recover로 처리한다. 기존 요청 파일은 실행하거나 지우기 전에 소유자와 처리 상태를 확인한다.

1. pending.json, active.json, Bot current와 두 서비스 상태·PID, 수동 요청, 시작 한도, 보존 압축본과 DB 임대를 확인한다. 차단만 남았어도 영수증을 지우거나 임의로 해제하지 않는다.
2. 미완료 거래가 있으면 원인 해소 후 같은 서비스로 recover를 실행한다. 정상 확정 뒤의 복귀는 새 백업 검증과 rollback을 사용한다. 방·목록·미정리 초대나 미확인 임대가 남으면 종료를 강행하지 않는다. 초대 정리와 자연 종료를 확인한다. 메모리의 재생 위치와 소켓은 인계되지 않는다. DB를 과거 상태로 복원하거나 자동으로 잔여 행을 비우지 않는다.
3. 9010과 9011의 준비 상태와 각 ID, 공개 원점의 ready, 상태판의 unit·InvocationID·CPU·메모리·재시작, 백업 나이와 외부 감시를 확인한다. 개설 재개와 Discord 초대·참여·정상 종료를 확인하고 수동 요청 유무, 이전 타이머 상태와 작업 결과를 대조한다. 문제 재현 시 비밀·URL·제어 본문을 기록하지 않는다.

## 관리자 systemd 회귀 시험

`tests/browser/watch_admin_lab.py`는 Pi 5의 전용 관리자 시험이다. 일반 pytest나 사용자용 리허설로 이 경로를 대체하지 않는다. 실행 전 검증한 최초 Python 릴리스와 기존 공동 승인 제어기가 필요하다. ARM64 패키지, 두 전환기 버전, 테스트 코드를 검토하고 전송 지문과 파일 소유권을 확인한다. 운영 요청과 미완료 거래가 없는 별도 시험 시간에만 실행한다.

1. root 전용 임시 폴더에 시험 스크립트와 저장소의 deploy/config.example.json, 검증한 review.tar.gz를 준비한다. 정식 생성기의 watch_slot.py와 watch-transition.service를 같은 폴더에 놓고 비교용 e30b95b의 두 파일은 이름 앞에 previous-를 붙인다. 각 파일의 지문은 위 표를 따른다.
2. 관리자 권한으로 `/usr/bin/python3 -IB watch_admin_lab.py`를 실행한다. 전환기 소스를 수정하지 않는다. 시험 유닛에서만 설정·SQLite·설치 경로와 서비스 제어 명령을 전용 마운트로 연결하고 실제 운영 서비스 제어를 차단한다. 임시 소켓으로 합성 키를 LoadCredential에 전달한다. Bot 상태 응답은 합성이며 Python과 ARM64 Watch는 별도 포트에서 실행한다.
3. 기존 종료 경로의 실패와 수정 후 정상 종료, 거래가 없는 재호출, 사전 검사 거부, 개설 차단·정지·확정 시점의 강제 종료, 후보 시작 거부, 키 제공 실패, 잠금 경합, 재호출과 Python·C# 복귀를 확인한다. 예상한 실패의 종료 상태와 복구된 릴리스·개설 상태·SQLite 보존을 함께 확인한다. 결과와 지문을 보관하고 이번 시험의 임시 폴더와 패키지를 정리한다.

## 사용자 유닛 격리 재현

Windows에서는 `python -B -m pytest scripts/tests/test_watch_slot.py scripts/tests/test_watch_admission.py scripts/tests/test_release_hooks.py scripts/tests/test_operator_assets.py`로 계약을 검사한다. 기존 `tests/browser/watch_slot_lab.py`는 차단 지원 Python과 C#을 별도 포트에서 검증한다.

실제 Pi 사용자 systemd 리허설은 별도 빈 `/tmp/watch-rehearsal.<무작위>`를 0700으로 준비한다. 해당 루트 아래 opt/discordbot/current 심볼릭 링크를 releases/r-f6ad7fd851a23279-0000000000000000으로 연결한다. 이 릴리스의 app에 기준 Git f6ad7fd의 src/discordbot과 deploy/launch.py, config.example.json, dependencies.pins만 넣는다. .venv는 Python 3.12의 복사형 오프라인 환경이고 심볼릭 링크가 없어야 한다. 루트에 watch_systemd_lab.py, watch_lab.py, watch_slot_lab.py, watch_slot.py와 검증한 review.tar.gz를 둔다. 패키지 지문은 시험 코드에 고정한다. 42671~42674가 비어 있는지 확인하고 이 루트에서 다음 순서로 실행한다.

```sh
opt/discordbot/current/.venv/bin/python -IB watch_systemd_lab.py setup
opt/discordbot/current/.venv/bin/python -IB watch_systemd_lab.py smoke
opt/discordbot/current/.venv/bin/python -IB watch_systemd_lab.py run
```

합성 DB와 임시 키, staging 설정, 사용자용 임시 유닛과 Bot health 대역을 쓴다. 실제 Discord나 운영 원점으로 연결하지 않는다. 강제 중단은 이 시험용 배포 프로세스만 대상으로 한다. 사용자용 임시 유닛 재생성은 운영 systemd의 누적 시작 제한이나 계정 간 권한을 증명하지 않는다.

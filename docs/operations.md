# Raspberry Pi 배포와 운영 가이드

## 서버 추가와 채널 점검

서버 관리 권한이 있는 사람이 설치를 승인합니다. 설치 후 해당 서버의 음악·공지·관리 채널을 구분해 확인합니다.
봇에는 사용할 채널의 읽기·보내기와 음성 연결·말하기 등 필요한 권한만 부여합니다.
음악 링크를 정리하는 채널에서만 메시지 관리 권한을 확인합니다. 서버 전체 관리자 권한을 기본으로 요청하지 않습니다.
초대 실패 시 설치 대상 서버, 앱 설치 범위, 역할과 채널별 권한 덮어쓰기를 차례로 확인합니다.
V1의 단일 서버 환경 변수나 과거 초대 링크는 재사용하지 않습니다.

## 현행 Bot·Watch의 배포와 장애 대응

2026-12-16부터 Python Bot과 ASP.NET Core 10 Watch를 독립 운영합니다. [Watch 전환 기록과 복구](../deploy/runbooks/watch-independent.md)에서 실행 ID와 Python 복귀판, 개설 차단과 해제, 종료 후 자동 복구와 수동 확인 방법을 확인합니다. Watch 전환 시 Bot을 재시작하지 않습니다. Cloudflare Tunnel, DNS, 인증과 SQLite 스키마 5를 유지합니다.

Python 복귀판이 필요한 동안에는 예약·수동 타이머가 활성이어도 Bot 갱신 및 수동 재시작이 제한됩니다. 기존 요청을 지우지 않습니다. 다음 정상 C# 설치본과 직전 C# 복구 압축본이 검증되면 분리 CLI를 포함한 Bot 단독 승격을 별도 승인받습니다. 정기 백업은 독립 실행됩니다.

변경을 인수할 때는 [소스와 설치본의 시험 범위](../README.md#required-source-and-installed-test-lanes)를 구분합니다.
원본에서만 실행하는 시험은 저장소의 설정과 보조 스크립트를 포함해 실행합니다.
설치본의 누락 모듈 오류를 없애려고 시험 도구나 개발 설정을 운영 패키지에 추가하지 않습니다.
Bot과 Watch가 각각 승인한 릴리스에서 준비 상태가 된 후에만 성공으로 기록합니다.
하나만 준비되면 정리를 중단하고 전환 기록, 이전 압축본의 지문, 두 서비스의 준비 실패 원인을 확인합니다.
작업 시간 초과 후에는 직전 결과와 잠금 소유 상태를 확인한 뒤 재시도합니다.

[승인 운영 도구](../deploy/runbooks/approved-operators.md)에서 입력 지문, 잠금과 중단 후 재개 조건을 먼저 확인합니다.
코드 승인 번들은 관리 도구를 포함하지 않습니다. 재설치 시 별도 ARM64 백업 런타임과 운영 도구를 대조하고
두 서비스의 현재 릴리스, 검증된 직전 압축본, 타이머와 복원 검증 표시를 함께 확인합니다.
이전 설치본 경로를 직접 가리키거나 정상 DB 위에 복원하지 않습니다.

원격은 비공개 데이터 저장소의 일반 갱신만 허용합니다. 작업 트리의 보존 개수와 Git 이력이 사용하는 공간을 따로 관측합니다.
최종 성공 시간이 오래됐거나 보존 작업이 미완료라면 새 실행 전에 단계별 로그와 보존 계획을 대조합니다.

전환 중에는 토큰을 사용하는 Bot 인스턴스를 하나만 유지합니다. 코드만 되돌릴 때는
기존 데이터 형식과의 호환성을 확인하고 최신 DB, WAL, 음악 상태를 함께 보존합니다.
이전 배포의 일회용 실행기나 승인 기록을 재사용하지 않습니다.
ARM64 지속 부하, 비정상 종료 복구, 복합 장애 검증은 각각 격리 환경에서 확인해야 합니다.
과거 시험에서 보류한 항목은 통과 실적에 포함하지 않습니다.

## 과거 전환 기록 · 대화 요약 종료 릴리스 적용 및 복구

이번 릴리스는 배포 유닛과 의존성 목록이 함께 바뀝니다. 코드 전용 배포 도구는
이 변경을 거부합니다. 새 `deploy/dependencies.pins`에 맞는 별도 ARM64 wheelhouse로
전체 릴리스를 준비하고, 이전 wheelhouse와 릴리스는 롤백용으로 보관합니다.
후보 자격증명 디렉터리에는 새 검증 도구가 요구하는 키만 준비합니다.

새 릴리스의 Discord 서비스 유닛을 적용할 때 기존 drop-in까지 포함해
`gemini_key` 바인딩이 제거됐는지 확인합니다. 공용 설정에 남은 `gemini_model`은
세 서비스 모두 무시합니다. 기존 설정·유닛·키는 이전 릴리스의 롤백 기간 동안 보관합니다.
명령 동기화가 끝나면 생일·음악·Watch 명령이 보이고 `/요약`이 사라졌는지 확인합니다.
복구할 때는 [롤백 절차](../deploy/runbooks/failed-deploy-rollback.md)에 따라 이전 릴리스와
그에 맞는 유닛·모델 설정·키를 함께 복원하고 명령을 다시 동기화합니다.

## 현재 실행 경로와 보존된 과거 절차

2026-10-18 로컬 소스 정리에서 루트 `main_bot.py`, `database_manager.py`,
`cogs/`, V1 자동 업데이트·백업·PO-token 설치 스크립트와 `envtemplate.txt`를
제거했습니다. 아래에 남아 있는 해당 경로, cron, `.env` 기반 예시는 과거 V1
설치 기록이며 새 checkout에서 실행하지 않습니다. 현재 설치·배포는
[승인한 코드 배포](#승인한-코드-배포), 복구는
[실패 배포 롤백](../deploy/runbooks/failed-deploy-rollback.md)을 따릅니다.
이 소스 정리는 Pi 서비스, 운영 데이터, 기존 immutable release와 rollback
자산을 변경하지 않습니다. `compatibility/v1`은 오프라인 비교용이며 서비스로 실행하지 않습니다.

본 문서는 **라즈베리파이 5** 기기에 봇을 설치하고 systemd·cron으로 운영하는
절차만 관리합니다. 제품 의도와 데이터 정책은 `product-spec.md`, 로컬 개발과
기능 개요는 루트 `README.md`를 참고합니다.

## 승인한 코드 배포

> 아래 공동 배포와 음악 패널 전환 예시는 분리 이전 기록입니다. 현행 Pi에서는 두 서비스를 함께 멈추는 절차를 실행하지 않습니다. 독립 운영은 위 [현행 절차](#현행-botwatch의-배포와-장애-대응)를 따릅니다.

Pi는 `/etc/discordbot/update.json`에서 지정한 승인 번들의 `refs/heads/approved`와 현재 릴리스를 비교한다. 매일 03:00–03:30 KST에 예약 업데이트가 실행되고 수동 요청은 1분마다 확인한다. 승인 버전이 같으면 서비스를 계속 실행한다. 목표는 매일 04시 KST, RPO 25시간이다. 운영 감시 기준을 함께 배포하기 전에는 기존 00·12시 타이머를 유지한다. 전환 시 기존 캘린더 드롭인을 대체하고 전용 daily 서비스에 연결한다. 배포 직전에는 기존 명령으로 검증 사본을 별도로 생성하며 6시간 미만을 요구한다.

### 병합한 PR 반영

운영자 PC에서 아래 순서로 진행한다. GitHub Actions 실행량을 사용하지 않는다. 정확한 병합 커밋, 직전 승인 번들, 호스트 키가 고정된 기존 SSH 설정이 필요하다. 테스트 전용 checkout에는 실제 데이터나 운영 설정을 복사하지 않는다.

1. `git fetch origin main`으로 병합본을 받은 뒤, 검토한 커밋 전체 SHA를 `$sourceCommit`에 지정한다. 그 커밋의 checkout에서 `python -B scripts/run_guarded_tests.py tests/`를 실행한다.
2. `$previousBundle`에 현재 운영판의 승인 번들, `$newBundle`에 아직 없는 출력 경로를 지정한다. 다음 PowerShell 명령은 검토한 Git 트리에서 배포 파일만 가져온다. 결과의 `source`는 공개 커밋이고 `approved`는 Pi에서 검증할 릴리스 커밋이다.

```powershell
$result = python -I -B deploy/tools/build_approved_bundle.py --repo . --previous $previousBundle --candidate $sourceCommit --output $newBundle
if ($LASTEXITCODE -ne 0) { throw '번들 생성 실패' }
$release = $result | ConvertFrom-Json
$release
```

3. `status=unchanged`면 운영판에 이미 같은 코드가 있다. `status=created`일 때만 변경 파일과 승인 SHA를 확인한 뒤 아래 명령을 Windows 터미널에서 실행한다. SSH 대상, 호스트 키 별칭, 고정된 known_hosts 파일, 전용 개인 키 경로는 기존 운영자 설정을 사용한다. `$receipt`에는 아직 없는 로컬 결과 파일 경로를 지정한다.

```powershell
$digest = (Get-FileHash -Algorithm SHA256 -LiteralPath $newBundle).Hash.ToLowerInvariant()
python -I -B deploy/tools/promote_approved_from_pc.py promote --bundle $newBundle --previous $release.previous --commit $release.approved --sha256 $digest --host $target --host-key-alias $hostAlias --known-hosts $knownHosts --identity $identityFile --receipt $receipt
```

4. Pi가 이전 승인 커밋, 새 번들의 계보, 기존 의존성 및 스키마 계약을 확인한다. 격리된 환경에서 ARM64 릴리스와 테스트를 준비한 뒤, 서비스 정지 상태의 암호화된 복구본을 검증하고 봇과 Watch를 함께 전환한다. 의존성·DB·배포 계약 변경에는 별도 배포 검증이 필요하다.
5. 결과 파일에서 `done=true`, `success=true`, `stage=deployed`와 승인 SHA를 확인하고 새 번들을 다음 배포의 이전 번들로 보관한다. 접속이 끊긴 경우 같은 SSH 설정으로 `observe --job <작업 ID>`를 실행해 Pi의 결과를 확인한다.

적용 후 이전 버전으로 되돌리려면 같은 도구에서 `promote`를 `rollback`으로 바꾸고 같은 두 커밋·번들·해시와 새로운 결과 파일 경로를 전달한다. 봇과 Watch의 준비 상태, 승인 소스, 세 타이머가 함께 복구됐는지 확인한다.

### 공개 음악 패널 전환

음악 전용 채널에서 봇 역할의 유효 권한에 채널 보기·기록 읽기·메시지 보내기·
링크 임베드·메시지 관리가 포함되는지 확인한다. 단독 링크가 대기열에 추가된 뒤에도
남으면 실행 릴리스와 채널별 권한 덮어쓰기를 확인한다. `music.ui_failed`의
`message_delete` 단계에서 HTTP 403은 삭제 권한을 점검할 신호다. 운영 검증에는
실제 사용자의 다음 정상 요청을 관찰하고, 기존 메시지를 일괄 삭제하지 않는다.

**Components V2에서 같은 형식으로 갱신할 때** (2026-12-11 기준 직전 승인 릴리스 `dac5bd3`).

1. 현재 릴리스·서비스 준비 상태와 이전 승인 번들을 대조하고, 활성 재생·대기열과 패널의 메시지 ID·핀 상태를 확인한다. 기록에는 실제 곡명·URL·사용자 ID를 남기지 않는다.
2. 기존 승인 번들 배포 절차로 전환한다. 새 게시자는 지정 채널에서 같은 봇이 작성한 패널의 고정 버튼 ID 아홉 개를 확인한 뒤 기존 메시지를 편집한다. 기록 읽기가 실패하면 권한과 서비스 상태를 먼저 확인한다. [승인한 코드 배포](#승인한-코드-배포)
3. 영수증의 승인 SHA와 실행 중인 릴리스, 봇·Watch의 준비 응답을 대조한다. 음악 채널에서 같은 메시지 ID·핀, 패널 개수, 검색·음량 입력창과 비공개 보관함을 확인한다. 음량 확인은 입력창만 열고 닫을 수 있다. 재생 중이면 현재 곡과 대기열의 연속성도 확인한다.
4. 직전 V2 릴리스로 복귀할 때는 같은 번들 쌍으로 승인 도구의 `rollback`을 실행한다. 직전 게시자가 기존 패널을 식별할 수 있도록 메시지를 보존하고, 복귀 후 같은 ID에서 버튼과 보관함을 다시 확인한다. Embed 전용 릴리스까지 복귀하는 경우에는 아래의 별도 인계 절차를 따른다.

**Embed 게시자를 처음 Components V2로 전환할 때**

1. 승인된 별도 시험 환경에서 검색 → 곡 선택 → 일시정지·재개 → 대기열 → 스킵을 확인한다. 긴 제목과 표지 없는 곡을 두 클라이언트의 라이트·다크 테마에서 보고, 재시작 뒤 같은 메시지의 보관함이 비공개로 열리는지 확인한다. 시험 환경이 없으면 실화면 미검증을 명시하고 운영자 판단을 받는다.
2. 배포 직전 봇·Watch의 실행 릴리스와 직전 승인 번들 참조·해시를 대조한다. 새 번들의 파일 차이가 검토한 범위와 일치하는지 확인한다. 봇이 접근하는 **모든 음악 채널**에서 대상 메시지의 링크·ID·작성자·원래 핀 상태를 운영자 기록에 남긴다. 봇의 채널 보기·기록 읽기·메시지 전송·Embed 링크 권한, 운영자의 핀·메시지 관리 권한을 확인한다.
3. 새 릴리스의 준비 확인이 실패하면 배포 도구가 이전 게시자를 자동 재시작할 수 있다. 요청이 없는 시간에 채널마다 최근 50개 중 같은 봇이 쓴 Embed가 대상 패널뿐인지 확인하고, 대상이 미고정이면 전환 전에 임시 고정한다. 패널이 없거나 여러 개이거나, 고정·확인이 실패하면 해당 상태를 해소할 때까지 전환을 보류한다.
4. [승인한 코드 배포](#승인한-코드-배포) 절차를 사용한다. 도구가 타이머를 멈추고 보존용 백업을 검증한 뒤, 작업 잠금 안에서 봇과 Watch의 정지·기록자 종료를 확인하고 체크포인트를 만든다. 별도 게시자를 실행하지 않는다. 서비스 기동 후 두 준비 응답·승인 소스·세 타이머와 배포 영수증을 확인한다.
5. 채널마다 기록한 ID에서 V2 패널 하나가 동작하고 검색·보관함이 비공개로 열리는지 확인한다. 성공 영수증과 패널을 확인한 뒤에만 임시 핀을 해제한다. 자동 복귀했다면 기존 Embed가 남은 채널에서는 같은 ID와 버튼을 확인하고, 이미 V2로 전환된 채널에서는 아래의 새 Embed 검증·핀 인계·정리부터 진행한다.

### 음악 패널을 Embed로 되돌리기

Discord에서 한 번 설정한 `IS_COMPONENTS_V2` 플래그는 제거할 수 없다. Embed 복구에는 새 메시지 ID가 필요하다. [Discord 컴포넌트 명세](https://docs.discord.com/developers/components/reference#what-is-a-component)

1. 전환 전 기록을 보고 대상 길드·채널·봇 작성자·음악 버튼·V2 메시지 ID를 확인한다. 기존 고정 여부를 보관하고, V2 패널이 고정되어 있지 않다면 임시로 고정한다. 구버전의 전용 채널 정리 중 이 메시지를 보전하기 위한 조치다. 고정 실패 시 여기서 멈춘다.
2. 조용한 시간에 신규 요청을 잠시 멈추고 **모든 설정 음악 채널**에서 복귀할 승인 릴리스의 패널 탐색 조건을 확인한다. 이 저장소의 이전 게시자는 최근 50개 중 같은 봇이 쓴 첫 Embed를 선택한다. 그 범위에 같은 봇이 작성한 다른 용도의 Embed나 신원이 불확실한 이전 음악 Embed가 남아 있으면 복귀를 보류하고 대상부터 확인한다.
3. 위 [승인 릴리스 롤백](#승인한-코드-배포) 절차로 V2 게시자를 정지하고 이전 게시자 하나만 시작한다. 이전 버전이 새 Embed와 버튼을 게시할 때까지 V2 패널을 고정해 둔다. 새 패널의 작성자와 ID를 확인하고 검색 모달과 비공개 보관함을 열어 콜백을 검증한다.
4. 원래 고정 패널이었다면 새 Embed를 먼저 고정한다. 새 패널의 정상 동작과 필요한 핀 인계를 확인한 뒤, 1단계의 ID와 일치하는 V2 메시지만 정리한다. 이전 게시자를 재시작해 새 Embed의 ID와 버튼 응답이 유지되는지 확인한다. 게시·버튼 검증·핀 인계가 실패하면 V2 메시지를 보전하고 실패한 단계부터 확인한다. 이 UI 복구에 DB나 음악 스냅샷 복원은 필요하지 않다.

## 확정된 새 Production 기준

> 아래는 초도 구축 당시의 조건입니다. 현행 Watch 공개 경로와 인증 구성을 변경하거나 다시 설치하는 지침으로 사용하지 않습니다.

- 장비는 Raspberry Pi 5, 운영체제는 **Ubuntu Server 24.04 LTS ARM64**다.
- 주 네트워크는 Wi-Fi가 아니라 Ethernet/LAN이다. 고정 주소·DHCP reservation과
  원격 관리 경로는 새 LAN 기준으로 staging에서 확인한다.
- 이 장비의 용도는 Discord Bot V2, Watch Web, SQLite, 필요한 media/runtime
  dependency와 운영 도구로 제한한다.
- 과거 Pi의 WordPress와 CloudPanel은 설치하거나 runtime baseline으로 복원하지 않는다.
- 기존 Cloudflare Tunnel/DNS 구성은 폐기된 상태다. Watch 공개 경로는 별도 승인된
  새 Tunnel/DNS/TLS 설정으로 만들고, 이전 tunnel credential이나 route를 재사용하지 않는다.
- 성능·자원 acceptance baseline은 이 깨끗한 환경을 구축한 뒤 staging에서 새로 측정한다.
- 현재 단계에서는 production DB migration/cutover를 실행하지 않는다.

---

## 🚀 1단계: 라즈베리파이 우분투 OS 설치 (가장 처음)

1. **PC**에서 [Raspberry Pi Imager](https://www.raspberrypi.com/software/) 프로그램을 다운로드하고 실행합니다.
2. PC에 라즈베리파이용 SD카드(또는 USB/SSD)를 꽂습니다.
3. Imager 프로그램에서 다음을 선택합니다.
   * **CHOOSE DEVICE (운영체제 장치 선택):** `Raspberry Pi 5`
   * **CHOOSE OS (운영체제 선택):** `Other general-purpose OS` -> `Ubuntu` -> **`Ubuntu Server 24.04 LTS (64-bit/ARM64)`**
   * **CHOOSE STORAGE (저장소 선택):** 연결한 SD카드/SSD 선택
4. `NEXT (다음)` 버튼을 누르면 **설정 커스터마이징 편집(OS Customisation)** 창이 뜹니다. `EDIT SETTINGS (설정 편집)`를 눌러 아래와 같이 맞춥니다.
   * **Hostname (호스트 이름):** `bot-server` (자유롭게 지정)
   * **✅ 사용자 이름 및 비밀번호 설정 (매우 중요!!):**
     * **사용자 이름(User):** `os`  **(기존 서버 설정이 `os` 기준이므로 반드시 `os`로 만드세요!)**
     * **비밀번호(Password):** 접속에 사용할 비밀번호 설정
   * **네트워크:** Ethernet cable을 연결하고 LAN을 주 연결로 사용합니다. Wi-Fi 설정은
     장애 복구용으로 별도 승인한 경우가 아니면 생략합니다.
   * **✅ 서비스(SERVICES):** `SSH 활성화 (Enable SSH)` 체크 (원격 접속을 위해 필수) -> `비밀번호 인증 사용` 선택
5. 저장을 누르고 `쓰기(YES)`를 눌러 설치를 완료합니다. 끝난 SD카드를 라즈베리파이5 에 꽂고 전원을 켭니다.

---

## 🔑 관리 PC의 SSH 키 설정

이 설정은 Windows 관리 PC에서 Raspberry Pi에 비밀번호를 매번 입력하지 않고
안전하게 접속하기 위한 절차입니다. 이미
`%USERPROFILE%\.ssh\id_ed25519` 파일이 있다면 새 키로 덮어쓰지 말고 기존 키를
사용합니다.

Windows PowerShell에서 키가 없을 때만 다음 명령을 실행합니다.

```powershell
ssh-keygen -t ed25519 -C "discordbot-admin"
```

일반적인 관리용 키에는 암호를 설정하고 Windows `ssh-agent`에 한 번 등록하는
방식을 권장합니다. 관리자 권한 PowerShell에서 서비스를 준비한 뒤, 일반
PowerShell에서 키를 등록합니다.

```powershell
# 관리자 권한 PowerShell
Set-Service -Name ssh-agent -StartupType Automatic
Start-Service ssh-agent

# 일반 PowerShell
ssh-add $env:USERPROFILE\.ssh\id_ed25519
```

공개 키(`.pub`)만 Pi에 등록합니다. 아래의 `botserver.local`은 실제 서버 주소가
다르면 해당 주소로 바꿉니다.

```powershell
Get-Content $env:USERPROFILE\.ssh\id_ed25519.pub |
  ssh os@botserver.local "umask 077; mkdir -p ~/.ssh; cat >> ~/.ssh/authorized_keys"
```

등록 후 새 PowerShell 창에서 접속을 확인합니다.

```powershell
ssh os@botserver.local "echo SSH_KEY_OK"
```

`SSH_KEY_OK`가 표시되면 정상입니다. 개인 키인 `id_ed25519`, 키 암호,
`.env` 내용은 문서·GitHub·메신저에 올리지 않습니다. `id_ed25519.pub`만
서버에 전달할 수 있습니다. 서버 운영체제를 다시 설치해 호스트 키가 바뀐
경우에는 경고를 무시하지 말고, 실제 서버가 맞는지 먼저 확인한 뒤 기존
`known_hosts` 기록을 정리합니다.

---

## 💻 2단계: 최신 업데이트 및 기초 프로그램 설치

라즈베리파이 전원이 켜지고 1~2분 뒤, SSH 원격 접속 프로그램(예: PuTTY)이나 직접 연결된 모니터/키보드를 통해 터미널 화면(검은 창)에 접속합니다.

접속하면 아래 명령어를 **한 줄씩 복사해서 붙여넣고 엔터**를 누르세요.

```bash
# 1. 우분투 시스템을 최신 상태로 업데이트
sudo apt update && sudo apt upgrade -y

# 2. 봇 구동에 필요한 필수 프로그램 설치 (파이썬, 깃, FFmpeg, Deno 설치 도구 등)
sudo apt install git python3 python3-venv python3-pip ffmpeg sqlite3 ntfs-3g curl unzip -y
```

YouTube가 요구하는 JavaScript challenge를 처리하도록 공식 Deno ARM64 바이너리를
검증한 뒤 `os` 사용자 전용 실행 경로에 설치합니다. 봇은 이 절대 경로를 yt-dlp에
직접 전달하므로 systemd의 PATH나 시스템 디렉터리를 변경할 필요가 없습니다.

```bash
cd /tmp
curl -fL https://github.com/denoland/deno/releases/latest/download/deno-aarch64-unknown-linux-gnu.zip -o deno-aarch64-unknown-linux-gnu.zip
curl -fL https://github.com/denoland/deno/releases/latest/download/deno-aarch64-unknown-linux-gnu.zip.sha256sum -o deno-aarch64-unknown-linux-gnu.zip.sha256sum
sha256sum -c deno-aarch64-unknown-linux-gnu.zip.sha256sum
unzip -o deno-aarch64-unknown-linux-gnu.zip
install -d -m 755 /home/os/.local/bin
install -m 755 deno /home/os/.local/bin/deno
rm deno deno-aarch64-unknown-linux-gnu.zip deno-aarch64-unknown-linux-gnu.zip.sha256sum
/home/os/.local/bin/deno --version
```

`/home/os/.local/bin/deno --version`의 첫 줄이 2.0.0 이상이어야 합니다. Python 패키지 설치 단계의
`yt-dlp[default]`는 현재 yt-dlp와 버전이 맞는 `yt-dlp-ejs` challenge solver를
함께 설치합니다. 곡별 PO Token 생성기는 코드를 받은 뒤 4단계의 전용 스크립트로
설치합니다.

---

## 📥 3단계: GitHub에서 봇 코드 다운로드 (Clone)

기존 서버 설정 경로(`WorkingDirectory=/home/os/bot`)를 맞추기 위해 아래 명령어를 순서대로 입력합니다.

```bash
# 1. os 사용자의 기본 폴더로 이동합니다.
cd /home/os

# 2. 깃허브에서 봇 코드를 'bot' 이라는 이름의 폴더로 다운로드 받습니다.
git clone https://github.com/lgw323/Bot.git bot

# 3. 방금 다운받은 bot 폴더로 들어갑니다.
cd bot
```

---

## 🐍 4단계: 파이썬 가상환경 만들기 및 라이브러리 설치

안전한 실행을 위해 파이썬 가상환경(`bot_env`)을 만들고 필요한 부품을 설치합니다. 터미널은 계속 `/home/os/bot` 위치여야 합니다.

```bash
# 1. 'bot_env' 라는 이름의 파이썬 가상환경을 만듭니다.
python3 -m venv bot_env

# 2. 가상환경에 접속합니다. (프롬프트 앞쪽에 (bot_env) 가 생겨야 정상입니다.)
source bot_env/bin/activate

# 3. 봇 실행에 필요한 모든 파이썬 라이브러리를 한 번에 설치합니다.
pip install -r requirements.txt

# 4. 계정 쿠키 없이 곡별 PO Token을 만드는 Deno 제공자를 설치합니다.
chmod 755 scripts/install_pot_provider.sh
scripts/install_pot_provider.sh

# 5. 실행 스크립트와 데이터 폴더에 필요한 최소 권한만 부여합니다.
chmod 755 scripts/auto_update.sh scripts/auto_backup.sh
install -d -m 700 data data/logs
```

`777`처럼 모든 사용자가 수정할 수 있는 권한은 사용하지 않습니다. 스크립트는
소유자만 수정하고 다른 사용자는 읽고 실행만 할 수 있으며, 데이터 폴더는 `os`
사용자만 접근할 수 있게 합니다.

PO Token 제공자는 `/home/os/.local/share/bgutil-ytdlp-pot-provider`에 버전 고정으로
설치됩니다. 상시 HTTP 포트를 열지 않고 음악 추출 요청 때만 Deno 스크립트를
실행하며, 토큰 캐시는 권한 `700`인
`/home/os/.cache/bgutil-ytdlp-pot-provider`에 둡니다. 설치는 임시 후보를 먼저
검증한 뒤 교체하므로 실패하면 기존 제공자를 유지합니다.

### 음악 재생 backend와 임시 cache

기본값은 `MUSIC_PLAYBACK_BACKEND=download`입니다. yt-dlp가 먼저 곡을 OS 임시
폴더의 guild별 cache에 완전히 받은 뒤 FFmpeg가 로컬 파일만 읽습니다. 기본 제한은
곡당 100MB, 전체 512MB, 미사용 24시간이며 Cog 종료 시 cache를 정리합니다. URL과
제목은 파일명에 넣지 않고 hash만 사용합니다.

```dotenv
MUSIC_PLAYBACK_BACKEND=download
MUSIC_CACHE_MAX_BYTES=536870912
MUSIC_TRACK_MAX_BYTES=104857600
MUSIC_CACHE_MAX_AGE_SECONDS=86400
```

새 backend에 운영 문제가 생기면 `.env`에서 아래처럼 바꾸고 서비스를 재시작하면
기존 직접 URL 재생 방식으로 즉시 rollback할 수 있습니다. `direct`는 일부 곡의
Googlevideo HTTP 403이 다시 발생할 수 있으므로 임시 rollback 용도입니다.

```dotenv
MUSIC_PLAYBACK_BACKEND=direct
```

---

## 🔑 5단계: 환경변수 설정 (.env 파일 옮기기)

봇이 구동되려면 디스코드 봇 토큰이 담긴 비밀번호 파일(`.env`)이 필요합니다.
라즈베리파이에서 직접 만들지 않고, **메인 PC의 명령 프롬프트(윈도우 cmd) 창에서 명령어 한 줄로 전송**하는 가장 깔끔한 방식을 사용합니다.

1. **메인 PC(현재 사용 중인 윈도우)**에서 키보드의 `Windows Key + R`을 누른 후, `cmd`를 입력해 검은색 창(명령 프롬프트)을 켭니다.
2. 아래 명령어를 그대로 복사해서 붙여넣고 엔터를 치세요. (현재 메인 PC의 봇 폴더로 이동)
   ```cmd
   cd Desktop\1_programming\4_python\DiscordBot
   ```
3. 다음 명령어를 입력해 `.env` 파일을 라즈베리파이 서버로 복사합니다. (`192.168.0.x` 부분은 라즈베리파이의 원격 접속 IP 주소로 바꿔주세요)
   ```cmd
   scp .env os@192.168.0.x:/home/os/bot/
   ```
4. 혹시 `Are you sure you want to continue connecting (yes/no)?` 라고 물어보면 `yes`를 치고 엔터를 누릅니다.
5. 라즈베리파이 접속 비밀번호를 입력하고 엔터를 치면 파일 전송이 1초 만에 깔끔히 완료됩니다!
6. 전송한 `.env`는 `os` 사용자만 읽고 쓸 수 있게 권한을 제한합니다.
   ```cmd
   ssh os@botserver.local "chmod 600 /home/os/bot/.env"
   ```
   서버 주소가 다르면 `botserver.local`을 실제 주소로 바꿉니다.

`.env`에는 암호화 키와 함께 백업 전용 비공개 저장소 주소가 있어야 합니다.
GitHub 토큰을 URL에 직접 넣지 말고, Pi에 설정된 Git 자격 증명을 사용합니다.
현재 프로젝트의 백업 저장소는 비공개 `lgw323/Bot-Data`이고 기본 브랜치는
`db-backup`입니다.

```dotenv
DB_ENCRYPTION_KEY=발급받은_기존_키
DB_BACKUP_REMOTE_URL=https://github.com/lgw323/Bot-Data.git
```

---

## ⚙️ 6단계: 서비스 데몬 설정 (Systemd - 자동 재시작 및 백그라운드 구동)

라즈베리파이를 껐다 켜도 봇이 24시간 내내 혼자 구동되도록 설정합니다.

```bash
# 1. 서비스를 관리하는 파일을 관리자 권한으로 엽니다.
sudo nano /etc/systemd/system/discordbot.service
```
👉 아래 내용을 전부 복사해서 붙여넣습니다. (하단의 **8단계 설정 백업본** 기반)

```ini
[Unit]
Description=Discord Music Bot
Wants=network-online.target
After=network-online.target

[Service]
User=os
WorkingDirectory=/home/os/bot

# 봇 실행 명령어 (가상환경 경로 주의)
ExecStart=/home/os/bot/bot_env/bin/python main_bot.py

# 봇이 죽으면 무조건 다시 시작 (핵심 안정성 기능)
Restart=always
# 실패 시 1초만에 연속 재시작하지 않고 5초 대기 (정전/인터넷 지연 방어)
RestartSec=5

[Install]
WantedBy=multi-user.target
```
👉 **`Ctrl + O` -> `Enter` -> `Ctrl + X`** 로 저장하고 나옵니다.

이제 서비스를 시스템에 등록하고 바로 봇을 켭니다.
```bash
# 2. 시스템 데몬 파일 새로고침
sudo systemctl daemon-reload

# 3. 부팅 시 자동 시작 등록
sudo systemctl enable discordbot.service

# 4. 지금 바로 봇 켜기
sudo systemctl start discordbot.service

# 5. 상태 확인 (초록색 글씨로 active (running) 이 뜨면 성공!)
sudo systemctl status discordbot.service
```
(상태 확인창에서 빠져나오려면 키보드 `q`를 누르세요.)

---

## ⏰ 7단계: 자동 업데이트 및 백업 스케줄러 등록 (Crontab)

GitHub에 새 코드가 올라오면 스스로 업데이트하고 영구적인 백업을 하기 위한 스케줄러 설정입니다.

```bash
# 1. 일반 크론탭 열기 (명령어 입력 시 에디터를 고르라고 나오면 보통 1번 nano 선택)
crontab -e
```
👉 파일 맨 아래에 다음 내용을 복사해서 붙여넣습니다.

```text
# 1. [실시간 감지] GitHub 코드 변경 또는 이전 실패를 확인하고 재시도 (5분 주기)
*/5 * * * * /home/os/bot/scripts/auto_update.sh

# 2. [일일 정기 점검] yt-dlp·EJS·PO Token 제공자를 점검하고 성공 시 봇 재시작 (매일 새벽 04:00)
3 4 * * * /home/os/bot/scripts/auto_update.sh --daily

# 백업은 전용 systemd 일정에서만 실행하며 cron에 추가하지 않는다.
```
👉 **`Ctrl + O` -> `Enter` -> `Ctrl + X`** 로 저장하고 나옵니다.

> DB 백업에는 `.env`의 유효한 `DB_ENCRYPTION_KEY`와
> `DB_BACKUP_REMOTE_URL`이 반드시 필요합니다. 백업 주소가 없으면 공개 코드
> 저장소로 대신 올리지 않고 실패합니다. 새
> `data/database_backup.sql`은 확장자와 경로는 유지하지만, 내용은 사용자 ID,
> 음악 정보와 SQL 구조까지 포함해 파일 전체가 암호화됩니다. 텍스트 편집기로
> SQL을 읽을 수 없는 것이 정상입니다. 복구할 서버에도 백업을 만들 때 사용한 것과
> 같은 키가 필요하므로 `.env`와 별도로 키를 안전하게 보관해야 합니다.
>
> 키가 없거나 잘못됐거나 SQL 생성·검증·암호화 확인이 실패하면 새 백업으로
> 교체하지 않고 마지막 정상 백업을 유지합니다. 예전 일부 필드 암호화 백업은
> 복구할 수 있지만, 앞으로 생성하는 백업은 파일 전체 암호화 형식입니다.
> SQL 생성, Pi의 날짜별 보관 또는 원격 `db-backup` 업로드 중 하나라도 실패하면
> 스크립트는 성공으로 처리하지 않고 `backup.log`에 실패 원인을 남깁니다. 따라서
> cron의 실행 결과와 로그를 함께 확인할 수 있습니다.
>
> 코드 변경을 발견하면 원격 `requirements.txt`를 먼저 읽고 `-U` 없이 필요한
> 패키지만 준비합니다. 이 과정이 성공한 뒤에만 코드를 `origin/main`으로
> 맞춥니다. 새 코드로 서비스가 정상 재시작한 뒤에는 이번에 폐기한 음성 수신,
> 음성 인식, 이전 YouTube 검색 및 옛 Gemini 패키지를 제거합니다. 제거 작업만
> 실패한 경우 실행 중인 봇은 유지하고 경고를 기록합니다. `--daily`는 YouTube
> 변경 대응이 필요한 `yt-dlp`, 그 버전에 맞는 `yt-dlp-ejs`, 버전 고정된
> PO Token 플러그인과 Deno 제공자를 함께 점검합니다. 제공자가 이미 같은 버전이면
> 다시 내려받지 않습니다.
>
> Git 조회, 패키지 설치 또는 서비스 재시작이 실패하면 성공 로그를 남기지 않으며
> `data/update_pending`을 만들어 다음 5분 cron 실행에서 다시 시도합니다. 새 코드로
> 재시작하지 못한 경우에는 직전 커밋으로 한 번 되돌리고 서비스를 복구합니다.
> 무한 반복은 하지 않으므로 `update.log`에 수동 확인 메시지가 있으면 아래 로그
> 확인 절차를 따르세요.
>
> 스크립트는 정상 배치 시 `git reset --hard origin/main`을 사용하므로 Pi에서 직접
> 수정한 파일은 여전히 보존되지 않습니다. Pi는 실행 전용 서버로 사용해야 합니다.

이제 일주일에 한 번씩 라즈베리파이 기기 자체를 강제로 껐다 켜서 메모리를 청소하는 관리자(sudo) 크론탭을 설정합니다.
```bash
# 2. 관리자용 크론탭 열기
sudo crontab -e
```
👉 파일 맨 아래에 다음 내용을 추가합니다. (매주 일요일 오전 5시 재부팅)

```text
0 5 * * 0 sudo /sbin/reboot
```
👉 마지막으로 저장하고 나옵니다. **`Ctrl + O` -> `Enter` -> `Ctrl + X`**

---

## 🛠️ 8단계: 운영 상태 확인

서비스 상태와 최근 systemd 로그를 확인합니다.

```bash
sudo systemctl status discordbot.service
sudo journalctl -u discordbot.service -n 100 --no-pager
```

봇 로그, 자동 업데이트 로그와 백업 로그를 각각 확인할 수 있습니다.

```bash
tail -f ~/bot/data/logs/system.log
tail -f ~/bot/data/logs/update.log
tail -f ~/bot/data/logs/backup.log
```

백업 성공 여부는 `backup.log`, 최근 로컬 복구본은 `data/archives/`, 원격 최신
복구본은 별도 비공개 저장소의 `db-backup` 브랜치에서 확인합니다. 실제 DB 교체나 SQL 복구는 데이터
손실 위험이 있으므로 대상 백업의 시점과 크기를 확인한 뒤 진행합니다.

`backup.log`에 `ERROR`가 있으면 그 실행에서는 원격 백업까지 완료되지 않은
것입니다. 오류를 해결한 뒤 다음 cron 실행을 기다리거나 스크립트를 다시 실행하고,
새 `Backup successful` 기록과 `db-backup` 브랜치의 갱신 시각을 함께 확인합니다.

🎉 **설치 및 환경 세팅이 모두 완료되었습니다!** 이제 디스코드에서 봇이 온라인인지 확인하고 사용하시면 됩니다.

## V2 operational notifications

Copy the `text` block from a failure/recovery message for investigation. `Time` is
UTC; `Event` retains the supported original event; `work_id` identifies music work
and `incident_id` links DB failure/recovery. `Recovery: pending` is not success.
`Recovery: recovered` follows two successful probes under the existing policy;
`latched; operator review required` remains a failure even if the underlying lock
later disappears. Missing recovery messages do not prove ongoing failure because
delivery can be unavailable or dropped. Check current readiness and journal in an
authorized operational session. `configure_step` identifies the fixed PRAGMA that
failed; admission counts are a snapshot, not proof of lock ownership. Music state
before/after describes the failing operation, not subsequent retry success.
`discord_log_format_failures` counts notices dropped during formatting or queue
admission; these failures do not propagate into the original application call and
do not print the private record as a fallback.

The optional Discord notification destination is a separate `logging.json` beside
the main configuration (`/etc/discordbot/logging.json` in production). Use the
`deploy/production/logging.example.json` template, replacing its placeholder with
the verified existing V1 log channel ID as an integer. Do not infer it from the
Watch `admin_channel`. Keep this non-secret but private selector root-owned and
readable by the existing service group, like the main configuration; no new
credential or unit permission is required. Deployment approval and destination
verification precede installing this file. Absence disables the notification
worker. Invalid contents fail closed before Discord login.

The main config version/schema is unchanged; prior releases ignore the sidecar,
so rollback does not require rewriting the main config or restoring old DB data.
The notification resource emits one connected/start notice and bounded, redacted
Discord-process warning/error summaries. Allowlisted Watch-web diagnostics are
forwarded through the signed loopback status call and revalidated by the Discord
process. `watch_diagnostic_pending` and `watch_diagnostic_dropped` expose the
bounded relay queue. The web process receives no Discord credential. Both source
components must be updated together; the public Watch API is unchanged. Missing
diagnostic rows from an older web process are accepted. Failures before login,
after listener shutdown, interrupted status responses, and process-exit losses
remain journal-only; delivery is best-effort. The operations panel uses this log channel. The approved-source update and manual timers are enabled on the current installation.
The October installation initially kept the update and manual timers disabled.
Inspect `discord_log_worker_enabled`, queue/drop/failure/delivery gauges and local
`discord.log_delivery_failed` / `discord.log_worker_unavailable` records when
delivery is absent. Failed notification delivery never grants access or changes
the destination. Live delivery must be verified after an approved startup; offline tests do not establish channel visibility or send permission.

## 승인한 운영 릴리스의 자동 업데이트와 수동 요청

> 아래는 공동 배포 시점의 초기 설정입니다. 현재 Pi는 두 서비스에 적용된 개별 진입 조건을 우선합니다. 예약과 수동 작업의 실행 조건 불충족은 갱신 성공으로 집계하지 않습니다.

`discordbot-update.timer`는 매일 03:00~03:30 KST에 운영 서버의 승인 브랜치를 확인합니다.
최초 승인 커밋은 `22d53d291706d07e6e5f0d5b610b974123ee49cd`입니다. 업데이트 서비스는
`/etc/discordbot/update.json`에 지정한 로컬 저장소에서 `refs/heads/approved`를 가져옵니다.
그 저장소의 `origin`은 관리자가 관리하는 `/etc/discordbot/approved-source.bundle`입니다.
같은 커밋과 의존성 묶음이면 현재 릴리스를 검증하고 `ok/unchanged`로 종료합니다.

`discordbot-manual.timer`는 부팅 후 60초, 이후에는 직전 처리 종료 60초 뒤에 요청함을 확인합니다.
요청함이 비었거나 이미 처리됐으면 운영 잠금을 획득하기 전에 검사를 마칩니다. 새 요청이나
중단된 요청은 기존 운영 워커가 처리합니다. Discord 서비스 상태 제어판의 실행 버튼은 비활성입니다.

첫 설정은 운영 PC에서 `deploy/tools/arm_approved_timers.py --help`에 나온 인수로 진행합니다.
운영자가 SSH 터미널에 Pi sudo 암호를 직접 입력합니다. 설치기는 실제 업데이트 서비스를 먼저
실행해 `unchanged`와 두 서비스의 실행 식별자를 확인한 후 두 타이머를 켭니다.
확인은 Pi에서 `systemctl list-timers --all discordbot-update.timer discordbot-manual.timer`로 합니다.
수동 타이머는 단조 시계를 쓰므로 달력 시각만 읽는 상태 페이지에서는 다음 실행 시각이 비어 있을 수 있습니다.

다음 버전을 승인할 때는 검토한 커밋 한 개를 `refs/heads/approved`로 가리키는 독립 Git 번들을
준비합니다. 빈 임시 저장소에서 `git bundle verify`와 해당 ref의 fetch를 실행하고, 가져온 전체
커밋 해시가 승인한 값인지 확인합니다. 해당 커밋의 의존성 핀과 ARM64 wheel 묶음도 대조합니다.
승인한 번들만 `/etc/discordbot`의 임시 파일에 root 소유·discordbot 그룹·0640으로 설치하고
같은 디렉터리 안에서 `approved-source.bundle`로 원자적으로 교체합니다. 새 버전의 실제 배포는
봇과 Watch Together를 재시작할 수 있습니다.

자동 실행을 되돌리는 명령은 `sudo systemctl disable --now discordbot-update.timer discordbot-manual.timer`입니다.
이미 시작한 작업의 진행 여부는 두 서비스의 상태에서 별도로 확인합니다.

## Inspect credential source metadata

`deploy/production/inspect-credential-bindings.py` reads actual systemd unit and drop-in `LoadCredential=` bindings, handles resets, rejects ambiguous declarations and reports stat-only source metadata. Protected/unreadable files are distinct from missing files. Run protected metadata checks in the approved administrative session; this tool never reads credential contents or creates keys.

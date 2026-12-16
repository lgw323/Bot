# DiscordBot V2 요구사항과 설계 계약

현재 동작은 [제품 명세](../product-spec.md), 배포·복구는 [운영 지침](../operations.md),
검증은 [소스와 설치본 시험](../../README.md#required-source-and-installed-test-lanes)을 따릅니다.
이 디렉터리의 단계별 기록은 작성 시점의 제약과 판단을 설명합니다.
서비스 상태와 과거 배포 승인을 현재 작업에 적용하지 않습니다.

- [최초 요구사항과 V1 분석](baseline/README.md)
- [설계 결정](current/architecture-decision-log.md), [요구사항과 시험 대응](current/requirement-test-trace.md), [당시 미결 사항](current/open-questions.md)
- [검증 도구와 근거](current/final-audit-document-index.md)
- [동시성·실패 대응](phases/phase-01/concurrency-failure-plan.md), [동작 보존 시험](phases/phase-01/characterization-contracts.md)
- [플랫폼](phases/phase-02/platform-contract.md), [데이터 호환성](phases/phase-03/data-compatibility-contract.md), [이관 리허설](phases/phase-03/migration-rehearsal.md)
- [Engagement](phases/phase-04/engagement-contract.md), [종료된 대화 요약](phases/phase-05/summary-contract.md)
- [Watch](phases/phase-06/watch-contract.md), [로컬 연결](phases/phase-06/loopback-contract.md)
- [음악](phases/phase-07/music-contract.md), [재생 상태](phases/phase-07/music-actor-contract.md), [캐시](phases/phase-07/media-cache-contract.md)
- [배포](phases/phase-08/deployment-contract.md), [백업과 복원](phases/phase-08/backup-restore-contract.md), [운영](phases/phase-08/operations-contract.md)
- [전환 계약](phases/phase-10/production-migration-contract.md), [설정 이관](phases/phase-10/config-migration-guide.md), [당시 전환 절차](phases/phase-10/cutover-runbook.md)

완료된 보고서와 원본 결과는 Git에서 `git show bf13912:docs/rebuild/<경로>`로 확인합니다.

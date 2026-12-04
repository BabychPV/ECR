import type { ValidationFindingDto } from '@/api/types';

/**
 * ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-0): ВИД знахідки рівня документа (ворота подання, `tableDefId = 0`) — за
 * `messageKey` відповіді сервера, а не за адресою («tableDefId = 0 → шапка») і не за текстом.
 *
 * - `sourceMonth` / `sourceProject` — місяць джерела (HSE400) не затверджено / у проєкті немає документа-джерела;
 * - `recalcPending` — іде перерахунок документа чи каскад від джерела (минає сам);
 * - `orphans` — рядки з утраченим посиланням на довідник;
 * - `hidden` — знеособлене «є зауваження поза вашою видимістю» (S6): місця немає за задумом;
 * - `other` — невідомий (новий) ключ воріт: показується з текстом сервера, без здогадів про причину.
 */
export type GateKind = 'sourceMonth' | 'sourceProject' | 'recalcPending' | 'orphans' | 'hidden' | 'other';

/** Підсумкова відмова подання (`ErrorCodes.SubmitBlocked`) — код усіх воріт і відмови «результати застаріли». */
export const SubmitBlockedRule = 'ECR-SUB-4221';

/** Ключі каталогу воріт — ті самі, що в сервері (`SourceMonthApprovalCheck`, `SourceCascadePendingCheck`, `SubmitBlockChecks`). */
export const GateKeys = {
  sourceMonth: 'err.ECR-SUB-4221.sourceMonthNotApproved',
  sourceProject: 'err.ECR-SUB-4221.sourceProjectMissing',
  cascadePending: 'err.ECR-SUB-4221.sourceCascadePending',
  ownRecalculation: 'err.ECR-SUB-4221.ownRecalculationPending',
  orphans: 'err.ECR-SUB-4221.orphanedRows',
  hidden: 'err.ECR-SUB-4221.hiddenIssues',
  staleResults: 'err.ECR-SUB-4221.staleMethodologyResults',
} as const;

/** Вид воріт документа; `null` — це не ворота (знахідка таблиці, шапка). Відповідь без ключа — старе «приховане». */
export function gateOf(finding: ValidationFindingDto): GateKind | null {
  if (finding.tableDefId !== 0 || finding.ruleCode !== SubmitBlockedRule) return null;
  switch (finding.messageKey ?? null) {
    case null:
    case GateKeys.hidden:
      return 'hidden';
    case GateKeys.sourceMonth:
      return 'sourceMonth';
    case GateKeys.sourceProject:
      return 'sourceProject';
    case GateKeys.cascadePending:
    case GateKeys.ownRecalculation:
      return 'recalcPending';
    case GateKeys.orphans:
      return 'orphans';
    default:
      return 'other';
  }
}

/**
 * Відмова «результати методологій застаріли» (рівня аркуша: `tableDefId ≠ 0`, ні рядка, ні колонки): за ключем; відповідь
 * без ключа (збережений до фіксу результат) — за формою відмови, як було.
 */
export function isStaleResults(finding: ValidationFindingDto): boolean {
  if (finding.tableDefId === 0 || finding.ruleCode !== SubmitBlockedRule) return false;
  if (finding.messageKey != null) return finding.messageKey === GateKeys.staleResults;

  return finding.rowKey === null && finding.columnCode === null;
}

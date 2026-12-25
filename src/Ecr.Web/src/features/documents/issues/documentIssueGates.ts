import type { ValidationFindingDto } from '@/api/types';

/**
 * ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-0): the KIND of a document-level finding (submission gate, `tableDefId = 0`) — by
 * the `messageKey` of the server response, not by the address («tableDefId = 0 → header») and not by the text.
 *
 * - `sourceMonth` / `sourceProject` — the source month (HSE400) is not approved / the project has no source document;
 * - `sourceMonthHidden` — the same source month for a reader who may not open the source document: there is nothing to open;
 * - `sourceOutdated` — the month was calculated from source data that has changed since; recalculating the sheet clears it;
 * - `recalcPending` — a document recalculation or a cascade from the source is running or about to be queued (passes by itself);
 * - `recalcOverdue` — a warning: the recalculation could not be queued for a long time; it does not stop the submission;
 * - `orphans` — rows with a lost reference to a registry;
 * - `hidden` — the depersonalized «there are remarks outside your visibility» (S6): no place by design;
 * - `other` — an unknown (new) gate key: shown with the server text, without guesses about the reason.
 */
export type GateKind =
  | 'sourceMonth'
  | 'sourceMonthHidden'
  | 'sourceProject'
  | 'sourceOutdated'
  | 'recalcPending'
  | 'recalcOverdue'
  | 'orphans'
  | 'hidden'
  | 'other';

/** The final submission refusal (`ErrorCodes.SubmitBlocked`) — the code of all gates and of the «results are out of date» refusal. */
export const SubmitBlockedRule = 'ECR-SUB-4221';

/** Gate catalog keys — the same as on the server (`SourceMonthApprovalCheck`, `SourceCascadePendingCheck`, `SubmitBlockChecks`). */
export const GateKeys = {
  sourceMonth: 'err.ECR-SUB-4221.sourceMonthNotApproved',
  sourceMonthHidden: 'err.ECR-SUB-4221.sourceMonthNotApprovedHidden',
  sourceProject: 'err.ECR-SUB-4221.sourceProjectMissing',
  sourceOutdated: 'err.ECR-SUB-4221.sourceDataChanged',
  cascadePending: 'err.ECR-SUB-4221.sourceCascadePending',
  ownRecalculation: 'err.ECR-SUB-4221.ownRecalculationPending',
  notQueued: 'err.ECR-SUB-4221.recalculationNotQueued',
  overdue: 'err.ECR-SUB-4221.recalculationOverdue',
  // A job of many documents that has not queued this one yet: it passes by itself as well.
  projectRecalculation: 'err.ECR-SUB-4221.projectRecalculationPending',
  registryRecalculation: 'err.ECR-SUB-4221.registryRecalculationPending',
  // A methodology was published and its recalculation starts in a moment. When it keeps failing, the server sends other keys
  // (`publishFailing…`; `openedMonthFailing…` after a month was opened, `queueFailing…` after a version migration or a change of a source): those do not pass by themselves, so they are
  // shown with the server text (`other`).
  publishWaiting: 'err.ECR-SUB-4221.publishWaiting',
  orphans: 'err.ECR-SUB-4221.orphanedRows',
  hidden: 'err.ECR-SUB-4221.hiddenIssues',
  staleResults: 'err.ECR-SUB-4221.staleMethodologyResults',
  neverCalculated: 'err.ECR-SUB-4221.neverCalculated',
  neverCalculatedNoRight: 'err.ECR-SUB-4221.neverCalculatedNoRight',
  staleSourceSheet: 'err.ECR-SUB-4221.staleSourceSheet',
  staleSources: 'err.ECR-SUB-4221.staleSources',
  staleSourcesNoRight: 'err.ECR-SUB-4221.staleSourcesNoRight',
  staleSourceMonths: 'err.ECR-SUB-4221.staleSourceMonths',
  staleSourceMonthsNoRight: 'err.ECR-SUB-4221.staleSourceMonthsNoRight',
  staleSourceMonthsHidden: 'err.ECR-SUB-4221.staleSourceMonthsHidden',
} as const;

/** Document gate kind; `null` — it is not a gate (a table finding, the header). A response without a key — the old «hidden». */
export function gateOf(finding: ValidationFindingDto): GateKind | null {
  if (finding.tableDefId !== 0 || finding.ruleCode !== SubmitBlockedRule) return null;
  switch (finding.messageKey ?? null) {
    case null:
    case GateKeys.hidden:
      return 'hidden';
    case GateKeys.sourceMonth:
      return 'sourceMonth';
    case GateKeys.sourceMonthHidden:
      return 'sourceMonthHidden';
    case GateKeys.sourceProject:
      return 'sourceProject';
    case GateKeys.sourceOutdated:
      return 'sourceOutdated';
    case GateKeys.cascadePending:
    case GateKeys.ownRecalculation:
    case GateKeys.notQueued:
    case GateKeys.projectRecalculation:
    case GateKeys.registryRecalculation:
    case GateKeys.publishWaiting:
      return 'recalcPending';
    case GateKeys.overdue:
      return 'recalcOverdue';
    case GateKeys.orphans:
      return 'orphans';
    default:
      return 'other';
  }
}

/** The month of the sheet was never calculated: cured by a recalculation, like results that are out of date, but not changed since one. */
export function isNeverCalculated(finding: ValidationFindingDto): boolean {
  return finding.messageKey === GateKeys.neverCalculated || finding.messageKey === GateKeys.neverCalculatedNoRight;
}

/** The sheet uses results of another sheet that are out of date: recalculating this one doesn't help, the text says what does. */
export function isStaleSource(finding: ValidationFindingDto): boolean {
  return (
    finding.messageKey === GateKeys.staleSourceSheet ||
    finding.messageKey === GateKeys.staleSources ||
    finding.messageKey === GateKeys.staleSourcesNoRight ||
    isStaleSourceMonths(finding)
  );
}

/** The same with numbers of other months: this month recalculated alone doesn't help either. */
export function isStaleSourceMonths(finding: ValidationFindingDto): boolean {
  return (
    finding.messageKey === GateKeys.staleSourceMonths ||
    finding.messageKey === GateKeys.staleSourceMonthsNoRight ||
    finding.messageKey === GateKeys.staleSourceMonthsHidden
  );
}

/**
 * The refusal «methodology results are out of date» (sheet level: `tableDefId ≠ 0`, no row, no column): by the key; a response
 * without a key (a result saved before the fix) — by the refusal's shape, as before.
 */
export function isStaleResults(finding: ValidationFindingDto): boolean {
  if (finding.tableDefId === 0 || finding.ruleCode !== SubmitBlockedRule) return false;
  if (finding.messageKey != null) return finding.messageKey === GateKeys.staleResults || isNeverCalculated(finding);

  return finding.rowKey === null && finding.columnCode === null;
}

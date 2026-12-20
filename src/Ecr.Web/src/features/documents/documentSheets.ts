import type { DocumentSummary } from '@/api/types';
import { localized } from '@/shared/i18n/localized';
import { isCopyStateKey } from './sheetCopies/sheetCopyTypes';

/** Document sheet in the list: code, human name, state. */
export interface SheetLabel {
  readonly code: string;
  readonly label: string;
  readonly state: string;
}

type SheetSource = Pick<DocumentSummary, 'sheetStates' | 'sheets'>;

/**
 * Document sheets in SHEET ORDER and with the name in the interface language.
 *
 * ⚠ `sheets` (with name and order) — first; without it — pairs of the
 * `sheetStates` dictionary with the code instead of the name. No name in any language — the label falls
 * back to the code (`S99819007` is better than an empty place).
 */
export function sheetLabels(document: SheetSource): SheetLabel[] {
  if (document.sheets !== undefined && document.sheets !== null && document.sheets.length > 0) {
    return document.sheets.map((sheet) => {
      const name = localized(sheet.nameL10n);

      return { code: sheet.code, label: name.length > 0 ? name : sheet.code, state: sheet.state };
    });
  }

  // ⚠ Copies (`CODE#id`) are not separate template sheets: they are not in the list (they are tabs of the sheet `CODE`).
  return Object.entries(document.sheetStates)
    .filter(([code]) => !isCopyStateKey(code))
    .map(([code, state]) => ({ code, label: code, state }));
}

/** Whether the document has states for the chosen period (without a period the dictionary is empty, `D-93`). */
export function hasSheetStates(document: Pick<DocumentSummary, 'sheetStates'>): boolean {
  return Object.keys(document.sheetStates).length > 0;
}

/**
 * Order of the "worst" state — a mirror of `DocumentListSummaryStore`
 * (`DocumentListSummaryResponse`): `Rejected > Draft > Submitted > Approved`.
 */
const Worst = ['Rejected', 'Draft', 'Submitted', 'Approved'] as const;

/**
 * DOCUMENT state in the list — the worst of the states of its sheets.
 *
 * ⛔ There is no scalar document state on the server (`D-93`); with exactly this rule
 * the server computes the counter strip above the list and the `state` filter. The column must
 * count the same way, otherwise a click on "2 Draft" would show rows with another state.
 *
 * ⚠ A state the rule does not know (a new server state) is returned as is — and
 * `StatusBadge` marks it as "attention", rather than hiding it behind a known word.
 * Without states (`null`) — no period chosen or no states for it.
 */
export function documentState(document: Pick<DocumentSummary, 'sheetStates' | 'workflowMode'>): string | null {
  // ✎ B147 (B75): the document template version for the period — without submission and approval (`workflowMode = None`): state
  // "no approval", not draft; sheet states (the server returns them as `Draft`) do not apply — also for 0 sheets.
  // The same rule — the `state=NoApproval` filter and the `noApproval` strip counter.
  if (document.workflowMode === 'None') return 'NoApproval';

  const states = Object.values(document.sheetStates);
  if (states.length === 0) return null;

  const unknown = states.find((state) => !(Worst as readonly string[]).includes(state));
  if (unknown !== undefined) return unknown;

  const worst = Worst.find((state) => states.includes(state)) ?? null;

  // ✎ UAT-recalc-ux: a draft next to submitted/approved — "partly submitted" (`02-contracts.md`, document
  // approval state; the same rule — the `state=PartlySubmitted` filter and the strip counter).
  if (worst === 'Draft' && states.some((state) => state === 'Submitted' || state === 'Approved')) {
    return 'PartlySubmitted';
  }

  return worst;
}

/** Known states of the "document × period" cell (`DocumentPeriodState.state`). */
const PeriodCellStates = ['Rejected', 'Draft', 'PartlySubmitted', 'Submitted', 'Approved'] as const;

/**
 * ✎ b14 documents-board-yearly: the DOCUMENT state for a YEAR — the same rule as on the server for the year counter strip
 * (`DocumentListSummaryStore.SummarizeYearAsync`) and the year `state` filter (`DocumentStore.WhereYearState`): cells —
 * "visible sheet × STARTED period of the year" without "no approval" periods. The server gives the state of each period
 * (`periodStates`, the same CASE over sheets), so the year folds from them without loss:
 * at least one period returned → `Rejected`; none submitted/approved → `Draft`; both submitted and unsubmitted exist →
 * `PartlySubmitted`; no unsubmitted, at least one submitted → `Submitted`; all approved → `Approved`. All started
 * periods without approval → `NoApproval`.
 *
 * ⛔ Root of the defect: the board took `sheetStates` (state for ONE chosen month, D-93), while the list is now always by year and
 * has no month — the dictionary is empty, and all documents fell into "no state", although the counters above the board counted them.
 *
 * ⚠ `started` — started periods of the project (calendar, state ≠ `Scheduled`): the server returns `Scheduled` months as `Draft`,
 * and they do not enter the yearly rule. Without the calendar (still in flight) — all periods: the state may for a moment say
 * "partly submitted" where after the calendar it will be "submitted".
 * Without `periodStates` (a non-year row) — the former per-month state (`documentState`).
 */
export function documentYearState(
  document: Pick<DocumentSummary, 'sheetStates' | 'workflowMode' | 'periodStates'>,
  started?: ReadonlySet<number>,
): string | null {
  const periods = document.periodStates;
  if (periods === undefined || periods === null) return documentState(document);

  return yearStateOfPeriods(periods, started);
}

/**
 * Yearly state from period states (the rule — in `documentYearState`). The same fold for a "year" document sheet
 * (`submission-target.monthColumns`: sheet state per month).
 */
export function yearStateOfPeriods(
  periods: readonly { readonly periodKey: number; readonly state: string }[],
  started?: ReadonlySet<number>,
): string {
  const inYear = started === undefined ? periods : periods.filter((period) => started.has(period.periodKey));
  if (inYear.length > 0 && inYear.every((period) => period.state === 'NoApproval')) return 'NoApproval';

  const cells = inYear.filter((period) => period.state !== 'NoApproval').map((period) => period.state);
  const unknown = cells.find((state) => !(PeriodCellStates as readonly string[]).includes(state));
  if (unknown !== undefined) return unknown;
  if (cells.includes('Rejected')) return 'Rejected';

  const unsent = cells.some((state) => state === 'Draft' || state === 'PartlySubmitted');
  const sent = cells.some((state) => state === 'PartlySubmitted' || state === 'Submitted' || state === 'Approved');
  if (!sent) return 'Draft';
  if (unsent) return 'PartlySubmitted';

  return cells.includes('Submitted') ? 'Submitted' : 'Approved';
}

import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import type { NeedsInputTable } from '@/features/grid/needsInputState';
import { needsInputHint } from '@/features/grid/needsInput';
import { unlistedLostRows, type TableAttention } from '@/features/grid/rowAttentionStore';
import { atLineStart, rowKeyText } from '@/features/grid/rowKeyText';
import { calcErrorCause } from '@/features/grid/calcError';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { periodNameOf, type PeriodName } from '../documentPeriod';
import { ruleLabel } from '../ruleLabel';
import { buildIssueCauses, formulaErrorsTruncated, namesOf, type IssueCause, type IssueCauseKind } from '../calculationIssuesPanelModel';
import { namedJobs } from '../calcStatus/calcStatusModel';
import { groupBySheet } from '../sheetCopies/sheetGroups';
import { isByMonth, periodOfTable, type PageTable } from '../tablesByMonth';
import { copyFieldsOf, sheetTabKey } from '../sheetCopies/sheetCopyTypes';
import type { MonthUnmatchedRows, UnmatchedRows } from '../useUnmatchedRows';
import { isHeaderFinding } from '../inspector/headerFinding';
import { gateOf, isNeverCalculated, isStaleResults, isStaleSource, isStaleSourceMonths, SubmitBlockedRule, type GateKind } from './documentIssueGates';
import { isLockedMissingInput, lockedMonthKey } from '@/features/calculationIssues/lockedMonths';
import { isPersonFacingIssue } from '@/features/calculationIssues/personFacing';
import type { CalculationIssue } from '@/features/calculationIssues/api';
import { waitingShown } from './waitingIssues';
import type { WaitingIssue } from './waitingValuesApi';

/**
 * ✎ D-584 (human 28.11: "the system must HELP, not flood with information"): ONE concept of a "document issue" —
 * what the person must fix in THIS document — and one model for the button above the grid, the Issues tab badge and
 * the list in it. Before, the button counted only validation findings, while calculation problems and empty required cells
 * lived in separate tables (calculation strip, Status tab): "the document has problems, but Issues says 0".
 *
 * Sources (each from live data, so a fixed item disappears by itself):
 * - findings of the last validation (server, whole document; after autosave the page quietly validates once more);
 * - empty required cells of mounted grids (`needsInputState`, instantly while typing) — they REPLACE the validation
 *   findings `ECR-CELL-0422` / `ECR-CALC-0437` of their table (same cells, but already stale);
 * - calculation problems (`calculation-issues`): B78 causes per sheet, identical causes of months — one item;
 *   the validation "Formula errors" (`FORMULA-ERROR`) are not repeated — they are the same cells;
 * - rows with a lost reference to a lookup (grids).
 *
 * NOT issues: service messages (save failure, conflict, edit recovery, "rounded") — the message line;
 * rows filtered out by the activity filter; closed months — a reference in a separate section, not counted.
 *
 * Each item is a chain "WHAT → WHERE → WHY → Go to": there is no item without a place or a reason.
 */

/** Level: an error blocks submission; a warning is worth fixing. */
export type IssueSeverity = 'error' | 'warning';

/**
 * List section (group heading): header, submission gate (`gate` — "hidden", unknown), source, required, rules,
 * calculation, references.
 */
export type IssueKind = 'header' | 'gate' | 'source' | 'waiting' | 'required' | 'rule' | 'calc' | 'link';

/** Where "Go to" leads. */
export type IssueTarget =
  | { readonly type: 'finding'; readonly finding: ValidationFindingDto }
  | { readonly type: 'cell'; readonly tableInstanceId: number; readonly rowKey: string; readonly columnCode: string | null;
      /** Month of the cell in a table that has its own rows in every month. */
      readonly periodKey?: number }
  // ✎ no-hardcode PR11 (review L #1286): the source-template document; `templateCode` — what the server named (`null` — any source of the document).
  | { readonly type: 'sourceDocument'; readonly periodKey: number; readonly templateCode: string | null }
  | { readonly type: 'source'; readonly documentId: number; readonly periodKey: number };

/** One row/cell of an item (the "N rows" expansion). */
export interface IssueEntry {
  readonly key: string;
  /** «Row 3 · Fuel · June 2026». */
  readonly where: string;
  /** Own text when it differs from the item heading (row rule message). */
  readonly text: string | null;
  readonly target: IssueTarget | null;
  /** The cell was edited after validation — "being re-checked", not counted. */
  readonly pending: boolean;
  /** Validation finding the item comes from (the "Split <month>" action of the `PERMIT-SPLIT` rule). */
  readonly finding?: ValidationFindingDto;
  /** Address for the "!" next to the row label (`requestAttentionFocus`). */
  readonly focusKey?: string;
}

export interface IssueItem {
  readonly id: string;
  /** Sheet tab key; `null` — the whole document (header, HSE400 source). */
  readonly sheetKey: string | null;
  readonly sheetName: string;
  /**
   * ✎ integ-issues-source-this-sheet: for a document-level item (`sheetKey === null`, HSE400 source) — the sheets of its known
   * affected rows; empty/absent — the sheets are unknown, the item is shown on every one.
   */
  readonly sheetKeys?: readonly string[];
  readonly kind: IssueKind;
  readonly severity: IssueSeverity;
  /** WHAT is wrong — in plain words. */
  readonly problem: string;
  /** WHERE — table, column, months. */
  readonly where: string;
  /** WHY / what to do. */
  readonly why: string | null;
  /** How many (without "being re-checked"). */
  readonly count: number;
  readonly unit: 'rows' | 'cells' | 'months' | 'issues';
  /** The counter is a lower bound (the server truncated the list). */
  readonly atLeast: boolean;
  /**
   * ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-3): NOT-updated dependent cells of a calculation cause — separate from `count`
   * (counted by "Show N places"); absent/0 — no dependents.
   */
  readonly dependent?: number;
  readonly entries: readonly IssueEntry[];
  /** Primary action. */
  readonly target: IssueTarget | null;
  /**
   * `recalculate` (✎ issue-recalc-action): a sheet finding without a cell "methodology results are stale" — the action is not
   * "go to" (there is no place) but "Recalculate" (the same action as in the page action row); its `target` is `null`.
   */
  readonly targetLabel: 'goTo' | 'openSource' | 'recalculate';
  /** Second action — show in the grid (for HSE400 — the cells waiting for it). */
  readonly secondary: IssueTarget | null;
  /** Technical (rule codes, formulas) — only in "Details". */
  readonly details: readonly string[];
  /** Calculation months of the item. */
  readonly calcMonths: readonly number[];
  /**
   * Calculation technical data (formulas, codes, steps, source dates) — data of the B78 panel, ONLY of this cause, per month; shown
   * in "Details" and only with the `Calculation.View` right.
   */
  readonly technical: readonly MonthUnmatchedRows[];
  /** Kind of calculation cause (`calc`/`source`); otherwise `null`. */
  readonly causeKind: IssueCauseKind | null;
  /** Template table of the item (`null` — several tables or document level) — for e2e and focus. */
  readonly tableDefId: number | null;
  /** Months the item concerns ("year" document); empty — the page period. */
  readonly periods: readonly number[];
  /** "!" focus keys (rows of this item). */
  readonly focusKeys: readonly string[];
  readonly order: number;
  /** Values of a source that wait for an approved month: drawn by `WaitingIssueRow`. */
  readonly waiting?: WaitingIssue;
}

export interface DocumentIssues {
  /** What is counted: by the button, the tabs, the toast and, with the same number, the list of documents. */
  readonly items: readonly IssueItem[];
  /** Shown below the counted ones and counted nowhere (D-616): a retired field that is read, what has changed since an approval. */
  readonly noted?: readonly IssueItem[];
  /** Values of sources left as approved: not issues, only to be found again. */
  readonly left?: readonly WaitingIssue[];
  /** Names of rows and columns, for the lists that name cells themselves. */
  readonly names?: IssueNames;
  /** Whether there is a validation result (otherwise sheets outside the mounted ones are not fully checked). */
  readonly checked: boolean;
  /**
   * ✎ integ-issues-freshness AC-0/AC-3: whether the calculation problems are fresh — `pending` (recalculation is running or waiting after an edit:
   * "Recalculating… issues will update"), `stale` (results are stale, no recalculation awaited: "may be outdated"),
   * `null`/absent — current or unknown.
   */
  readonly calcState?: CalcFreshness;
  /**
   * ✎ fx-issues-counters-1215: keys of sheet tabs whose page month is SUBMITTED or APPROVED: their empty inputs are not
   * counted (human decision 02.12), and an empty "This sheet" says exactly this. Absent — unknown/none.
   */
  readonly lockedSheets?: ReadonlySet<string>;
}

/** Freshness of calculation problems in Issues. */
export type CalcFreshness = 'pending' | 'stale' | null;

/**
 * Freshness by calculation state (`calc-status`): job queued/running — `pending`; results stale and there are cells saved
 * after the run (the quiet auto-recalculation Q2 is already coming) — `pending`; stale without them — `stale`. A calculation owed without a
 * job (F199) may wait for hours: the issues may be old, but nothing recalculates them, so it is `stale` too.
 */
export function calcFreshnessOf(
  status: { readonly activeJobs: readonly unknown[]; readonly resultsStale?: boolean | null; readonly staleMonths?: readonly { readonly recalculable: boolean }[] } | undefined,
  savedSinceRun: number,
): CalcFreshness {
  if (status === undefined) return null;
  if (namedJobs(status.activeJobs).length > 0) return 'pending';
  const stale = status.resultsStale === true || (status.staleMonths ?? []).some((month) => month.recalculable);
  if (!stale) return status.activeJobs.length > 0 ? 'stale' : null;

  return savedSinceRun > 0 ? 'pending' : 'stale';
}

/** How to name a row and a column (the page knows the slices in the cache). */
export interface IssueNames {
  readonly rowName: (tableInstanceId: number, rowKey: string, rowNumber: number | null) => string;
  readonly columnName: (tableInstanceId: number, columnCode: string) => string;
}

/** Cells edited after validation: `"{tableDefId}|{rowKey}|{columnCode}"` and rows `"{tableDefId}|{rowKey}|*"`. */
export type EditedCells = ReadonlySet<string>;

export const editedCellKey = (tableDefId: number, rowKey: string, columnCode: string | null): string =>
  `${String(tableDefId)}|${rowKey}|${columnCode ?? '*'}`;

export interface IssueSources {
  readonly tables: readonly PageTable[];
  readonly periodKey: number;
  readonly yearLayout: boolean;
  /** Validation findings; `null` — not validated. */
  readonly messages: readonly ValidationFindingDto[] | null;
  /** Calculation problems: months (originals and each copy — a separate entry). */
  readonly calc: readonly MonthUnmatchedRows[];
  readonly needsInput: readonly NeedsInputTable[];
  readonly attention: readonly TableAttention[];
  readonly edited: EditedCells;
  readonly names: IssueNames;
  /** Names of the periods of the document; not set - they are months. */
  readonly periodName?: PeriodName | undefined;
  /**
   * ✎ integ-issues-freshness AC-0: cells saved after the run the calculation lists come from (`calcSavedCellKey`).
   * "Missing input" of such a cell, if it is already NOT empty in the grid, is not shown until recalculation ends. Not set — nothing.
   */
  readonly calcSaved?: ReadonlySet<string>;
  /**
   * ✎ integ-required-inputs-submit-gap AC-3 (human 02.12): months locked by the workflow (submitted / approved) —
   * `lockedMonthKey(tableDefId, periodKey)`. "Missing input" of such a month is neither shown nor counted (saved problems
   * are not deleted); returning the month to draft brings them back. Not set — nothing.
   */
  readonly lockedMonths?: ReadonlySet<string>;
  /**
   * fx-doc-list-year-issue-counts: monthly layout — template tables whose sheet (the original) is SUBMITTED or APPROVED in the page
   * month: the saved findings "missing input" (`MissingInputRule`) of such a sheet are neither shown nor counted, the same rule as
   * in the document list (`DocumentIssueCounts`). Not set — nothing.
   */
  readonly submittedTables?: ReadonlySet<number>;
  /** Values of sources that wait for an approved month (`calculation-issues.waitingValues`). */
  readonly waiting?: readonly WaitingIssue[];
  /** Calculations of the month that read a retired registry field (`retiredReadIssues`). */
  readonly retired?: readonly IssueItem[];
  /** Gas compositions the months were calculated with that do not add up to 100 % (`compositionIssues`). */
  readonly compositions?: readonly IssueItem[];
  /** Approved months whose inputs have changed since (`approvedMonthIssues`). */
  readonly approvedMonths?: readonly IssueItem[];
  /** How numbers came about that were given all the same (`registryNoteIssues`). */
  readonly registryNotes?: readonly IssueItem[];
  /**
   * ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-4): freshness of calculation problems (`calcFreshnessOf`). `pending` — recalculation
   * is running or waiting after an edit: "results are stale" with a manual "Recalculate" is then not shown (the recalculation itself
   * cures it), and the "recalculation in progress" gate is not an item but this very `pending`. Not set — as `null`.
   */
  readonly calcState?: CalcFreshness;
}

/** Validation rules replaced by the live list of required cells of a mounted table. */
export const RequiredRules: ReadonlySet<string> = new Set(['ECR-CELL-0422', 'ECR-CALC-0437']);
/** An empty required input of a methodology. */
export const MissingInputRule = 'ECR-CALC-0437';
/** Formula errors in the validation result — the same cells as in the calculation problems. */
export const FormulaErrorRule = 'FORMULA-ERROR';

/** Section order: document, then (within a sheet) required, rules, calculation, references. */
const KindOrder: Readonly<Record<IssueKind, number>> = { header: 0, gate: 1, source: 2, waiting: 3, required: 4, rule: 5, calc: 6, link: 7 };

/**
 * Calculation problems that are NOT a person's problem (reference) — ONE rule with the navigator table badge
 * (✎ integ-issues-freshness AC-2; package C changes it only in `personFacing.ts`).
 */
export { isPersonFacingIssue };

/**
 * ✎ integ-issues-freshness AC-0/AC-1(a): a cell saved AFTER the shown calculation run (`savedEdits`,
 * `calcSavedCellKey`) — `"{instance}|{row}|{column}"`.
 */
export const calcSavedCellKey = (tableInstanceId: number, rowKey: string, columnCode: string): string =>
  `${String(tableInstanceId)}|${rowKey}|${columnCode}`;

const NoLockedMonths: ReadonlySet<string> = new Set<string>();

function lockedMonthsOf(sources: Pick<IssueSources, 'lockedMonths'>): ReadonlySet<string> {
  return sources.lockedMonths ?? NoLockedMonths;
}

interface SheetInfo {
  readonly key: string;
  readonly name: string;
  readonly ordinal: number;
}

function tableKey(tableCode: string, copy: number | null): string {
  return copy === null ? tableCode : `${tableCode}#${String(copy)}`;
}

function tableName(table: DocumentTableDto): string {
  return localized(table.tableNameL10n) || table.tableCode;
}

function joinWhere(parts: readonly (string | null | undefined)[]): string {
  return parts.filter((part): part is string => typeof part === 'string' && part.length > 0).join(' · ');
}

/**
 * Model of the list: items grouped by sheet and section, identical causes — one item with "N rows".
 * ⛔ SECURITY (P1): items only from tables the server returned in the structure (`tables`) — as before in Issues.
 */
export function buildDocumentIssues(sources: IssueSources): DocumentIssues {
  const { tables, names } = sources;
  const monthLabel = sources.periodName ?? periodNameOf;
  // "June 2026", "June, July 2026" — months of the cause.
  const monthsLabel = (months: readonly number[]): string => namesOf([...new Set(months)].sort((a, b) => a - b).map((month) => monthLabel(month)), 4);
  const sheets = new Map<string, SheetInfo>();
  for (const group of groupBySheet([...tables])) sheets.set(group.key, { key: group.key, name: group.name, ordinal: group.ordinal * 1000 + group.copyOrdinal });
  const sheetOfTable = (table: DocumentTableDto): SheetInfo => {
    const key = sheetTabKey(table.sheetCode, copyFieldsOf(table).sheetCopyId);
    return sheets.get(key) ?? { key, name: localized(table.sheetNameL10n) || table.sheetCode, ordinal: table.sheetOrdinal * 1000 };
  };
  const byInstance = new Map(tables.map((table) => [table.tableInstanceId, table]));
  // A validation finding addresses a template table: the original (validation — by originals).
  const byDef = new Map<number, DocumentTableDto>();
  for (const table of tables) {
    const known = byDef.get(table.tableDefId);
    if (known === undefined || ((known.sheetCopyId ?? null) !== null && (table.sheetCopyId ?? null) === null)) byDef.set(table.tableDefId, table);
  }

  const items: IssueItem[] = [];
  const order = (sheet: SheetInfo | null, kind: IssueKind, severity: IssueSeverity, table?: DocumentTableDto): number =>
    (sheet === null ? 0 : 1 + sheet.ordinal) * 1e6 + KindOrder[kind] * 1e5 + (severity === 'error' ? 0 : 5e4) + (table?.tableOrdinal ?? 0);

  /*
   * ✎ D-584 (live pass 28.11: the same 17 rows — both "Status is empty" and "not included in calculation"): one cause — one
   * item. A row that has an open required cell (this table, this month or a column without a month) — its
   * "not calculated / rule did not match" of the calculation is a CONSEQUENCE: not listed or counted separately, and the item of the
   * required value says the row is not calculated without it. Key — `"{instance}|{row}|{month|*}"`.
   */
  const requiredRows = new Set<string>();
  const requiredRowKey = (tableInstanceId: number, rowKey: string, month: number | null): string =>
    `${String(tableInstanceId)}|${rowKey}|${month === null ? '*' : String(month)}`;
  const absorbedRows = new Set<string>();
  /** Items of required TEMPLATE columns: their "why" does not mention calculation — appended if rows are not calculated. */
  const templateRequired = new Set<string>();

  // ── 1. Empty required cells of mounted grids (live) ────────────────────────────────────────────────
  const liveRequired = new Set<number>();
  for (const live of sources.needsInput) {
    const table = byInstance.get(live.tableInstanceId);
    if (table === undefined || live.periodKey !== periodOfTable(table, sources.periodKey)) continue;
    liveRequired.add(table.tableDefId);
    const sheet = sheetOfTable(table);
    const groups = new Map<string, { column: string; level: 'block' | 'warn'; why: string; cells: typeof live.cells[number][] }>();
    for (const cell of live.cells) {
      // "Missing input" from the calculation list is a calculation item below, not a second one here.
      if (cell.source === 'calcIssue') continue;
      requiredRows.add(requiredRowKey(table.tableInstanceId, cell.rowKey, sources.yearLayout ? (cell.ownerPeriodKey ?? null) : null));
      const id = `${cell.columnCode}|${cell.level}`;
      const group = groups.get(id) ?? { column: cell.columnCode, level: cell.level, why: needsInputHint(cell), cells: [] };
      group.cells.push(cell);
      groups.set(id, group);
    }
    for (const [id, group] of groups) {
      const column = names.columnName(table.tableInstanceId, group.column);
      const severity: IssueSeverity = group.level === 'block' ? 'error' : 'warning';
      const entries = group.cells.map((cell): IssueEntry => ({
        key: `${String(table.tableInstanceId)}:${cell.rowKey}:${cell.columnCode}`,
        where: joinWhere([
          atLineStart(names.rowName(table.tableInstanceId, cell.rowKey, null)),
          sources.yearLayout && cell.ownerPeriodKey != null ? monthLabel(cell.ownerPeriodKey) : null,
        ]),
        text: null,
        target: { type: 'cell', tableInstanceId: table.tableInstanceId, rowKey: cell.rowKey, columnCode: cell.columnCode },
        pending: false,
      }));
      if (group.cells.some((cell) => cell.source === 'template')) templateRequired.add(`required:${String(table.tableInstanceId)}:${id}`);
      items.push({
        id: `required:${String(table.tableInstanceId)}:${id}`,
        sheetKey: sheet.key,
        sheetName: sheet.name,
        kind: 'required',
        severity,
        problem: t('inspector.issues.required.problem', { column }),
        where: joinWhere([tableName(table), column]),
        why: group.why,
        count: entries.length,
        unit: 'cells',
        atLeast: false,
        entries,
        target: entries[0]?.target ?? null,
        targetLabel: 'goTo',
        secondary: null,
        details: [],
        calcMonths: [],
        technical: [],
        causeKind: null,
        tableDefId: table.tableDefId,
        periods: sources.yearLayout ? uniqueSorted(group.cells.map((cell) => cell.ownerPeriodKey ?? null)) : [],
        focusKeys: [],
        order: order(sheet, 'required', severity, table),
      });
    }
  }

  // ── 2. Validation findings ──────────────────────────────────────────────────────────────────────────────
  const findingGroups = new Map<string, { table: DocumentTableDto | null; findings: ValidationFindingDto[] }>();
  // ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-0/1): document-level submission gate — its own kind (by `messageKey`); the item
  // is built AFTER calculation and grids (section 5): the gate is dropped when a live item of the same cause already exists.
  const gates: { readonly gate: GateKind; readonly finding: ValidationFindingDto }[] = [];
  const calcPending = sources.calcState === 'pending';
  for (const finding of sources.messages ?? []) {
    if (finding.ruleCode === FormulaErrorRule) continue;
    if (finding.tableDefId === 0) {
      const gate = gateOf(finding);
      if (gate !== null && gate !== 'hidden') {
        gates.push({ gate, finding });
        continue;
      }
      if (!isHeaderFinding(finding) && finding.ruleCode !== SubmitBlockedRule) continue;
      const id = `doc|${finding.ruleCode}|${finding.severity}`;
      const group = findingGroups.get(id) ?? { table: null, findings: [] };
      group.findings.push(finding);
      findingGroups.set(id, group);
      continue;
    }
    // ⛔ The table is not among the visible ones — the finding does not exist for this person.
    const table = byDef.get(finding.tableDefId);
    if (table === undefined) continue;
    // ✎ P-1204-ISSUES-FINAL (AC-4): recalculation is running — "results are stale" with a manual "Recalculate" is not shown: it is cured by
    // the recalculation itself (the "Recalculating…" row above the list), and two contradicting hints at once confuse.
    if (calcPending && (isStaleResults(finding) || isStaleSource(finding))) continue;
    // The live model of required cells of this table already shows the same — without a stale copy.
    if (RequiredRules.has(finding.ruleCode) && finding.rowKey !== null && liveRequired.has(finding.tableDefId)) continue;
    // ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-3): yearly view — a finding of a month locked by the workflow
    // (submitted / approved) is neither shown nor counted, like "Missing input" (`lockedMonths`); the saved finding is not
    // deleted — returning the month to draft brings it back.
    if (sources.yearLayout && finding.periodKey != null && lockedMonthsOf(sources).has(lockedMonthKey(finding.tableDefId, finding.periodKey))) continue;
    if (finding.ruleCode === MissingInputRule && sources.submittedTables?.has(finding.tableDefId) === true) continue;
    const id = `${String(finding.tableDefId)}|${finding.ruleCode}|${finding.columnCode ?? ''}|${finding.severity}`;
    const group = findingGroups.get(id) ?? { table, findings: [] };
    group.findings.push(finding);
    findingGroups.set(id, group);
  }
  for (const [id, group] of findingGroups) {
    const first = group.findings[0]!;
    const severity: IssueSeverity = first.severity === 'Error' ? 'error' : 'warning';
    const table = group.table;
    const header = table === null && isHeaderFinding(first);
    const sheet = table === null ? null : sheetOfTable(table);
    const required = RequiredRules.has(first.ruleCode) && first.columnCode !== null;
    // ✎ issue-recalc-action: submission refusal "methodology results are stale" (`ValidateDocumentHandler`) — SHEET level:
    // the table is only the first table of the sheet (address), no row or column; "Go to" leads nowhere, the cure is recalculation.
    const staleResults = table !== null && isStaleResults(first);
    const staleSource = table !== null && isStaleSource(first);
    // ✎ D-584: the column header — from the finding itself (server, in the reader's language), not a code: the item does not change look when
    // the grid mounts and the live list of required cells replaces the finding.
    const column =
      table !== null && first.columnCode !== null ? (first.columnHeader ?? names.columnName(table.tableInstanceId, first.columnCode)) : null;
    const problem = required && column !== null ? t('inspector.issues.required.problem', { column }) : first.message;
    const entries = group.findings.map((finding, index): IssueEntry => {
      const rowKey = finding.rowKey;
      const pending =
        table !== null &&
        rowKey !== null &&
        (sources.edited.has(editedCellKey(table.tableDefId, rowKey, finding.columnCode)) ||
          (finding.columnCode === null && sources.edited.has(editedCellKey(table.tableDefId, rowKey, null))));
      const navigable = finding.tableDefId !== 0 || isHeaderFinding(finding);
      if (required && table !== null && rowKey !== null && !pending) {
        requiredRows.add(requiredRowKey(table.tableInstanceId, rowKey, sources.yearLayout ? (finding.periodKey ?? null) : null));
      }

      return {
        key: `${id}#${String(index)}`,
        where: joinWhere([
          table === null || rowKey === null ? null : atLineStart(names.rowName(table.tableInstanceId, rowKey, null)),
          // The column is already in the item heading (an item is one column).
          sources.yearLayout && finding.periodKey != null ? monthLabel(finding.periodKey) : null,
        ]),
        text: required || finding.message === problem ? null : finding.message,
        target: navigable ? { type: 'finding', finding } : null,
        pending,
        finding,
        ...(rowKey === null || table === null ? {} : { focusKey: `finding:${String(finding.tableDefId)}:${rowKey}` }),
      };
    });
    const counted = entries.filter((entry) => !entry.pending);
    if (required && first.ruleCode === 'ECR-CELL-0422') templateRequired.add(`rule:${id}`);
    items.push({
      id: `rule:${id}`,
      sheetKey: sheet?.key ?? null,
      sheetName: sheet?.name ?? '',
      kind: table === null ? (header ? 'header' : 'gate') : required ? 'required' : 'rule',
      severity,
      problem,
      where: header
        ? t('document.header.title')
        : table === null
          ? ''
          : joinWhere([tableName(table), column, sources.yearLayout ? monthsLabel(periodsOf(group.findings)) : null]),
      why:
        first.ruleCode === SubmitBlockedRule
          ? staleSource
            ? t(isStaleSourceMonths(first) ? 'inspector.issues.why.staleSourceMonths' : 'inspector.issues.why.staleSource')
            : submitBlockedWhy(staleResults, t, isNeverCalculated(first))
          : required
            ? requiredWhy(first)
            : severity === 'error'
              ? t('inspector.issues.why.blocksSubmit')
              : t('inspector.issues.why.warning'),
      // F12: the line about the numbers that are not listed stands for all of them, as in the document list.
      count: counted.reduce((sum, entry) => sum + (entry.finding?.numbers ?? 1), 0),
      unit: table === null || first.rowKey === null ? 'issues' : required ? 'cells' : 'rows',
      atLeast: false,
      entries,
      target: staleResults || staleSource ? null : ((counted[0] ?? entries[0])?.target ?? null),
      targetLabel: staleResults ? 'recalculate' : 'goTo',
      secondary: null,
      details: required ? [] : [t('inspector.issues.ruleCode', { code: first.displayCode ?? ruleLabel(first.ruleCode) })],
      calcMonths: [],
      technical: [],
      causeKind: null,
      tableDefId: table?.tableDefId ?? null,
      periods: sources.yearLayout ? periodsOf(group.findings) : [],
      focusKeys: entries.flatMap((entry) => (entry.focusKey === undefined ? [] : [entry.focusKey])),
      order: order(sheet, table === null ? (header ? 'header' : 'gate') : required ? 'required' : 'rule', severity, table ?? undefined),
    });
  }

  // ── 3. Calculation problems ───────────────────────────────────────────────────────────────────────
  interface CalcAcc {
    sheet: SheetInfo | null;
    cause: IssueCause;
    count: number;
    dependent: number;
    months: number[];
    cells: Map<string, { cell: NonNullable<IssueCause['cells']>[number]; month: number }>;
    subjects: Set<string>;
    indicators: Set<string>;
    /** ✎ fx-doc-workflow-ux AC-3 (A-08): allowed row codes (combinations from table hints) for the cause "rule not found". */
    allowed: Set<string>;
    tables: Set<string>;
    firstTable: DocumentTableDto | undefined;
    atLeast: boolean;
    technical: MonthUnmatchedRows[];
  }
  const calc = new Map<string, CalcAcc>();
  const accumulate = (
    sheet: SheetInfo | null,
    cause: IssueCause,
    month: number,
    firstTable: DocumentTableDto | undefined,
    technical: UnmatchedRows,
    atLeast = false,
  ): void => {
    const id = `${sheet?.key ?? 'doc'}|${cause.key}`;
    const known = calc.get(id);
    const acc: CalcAcc = known ?? {
      sheet,
      cause,
      count: 0,
      dependent: 0,
      months: [],
      cells: new Map(),
      subjects: new Set(),
      indicators: new Set(),
      allowed: new Set(),
      tables: new Set(),
      firstTable,
      atLeast: false,
      technical: [],
    };
    acc.technical.push({ periodKey: month, rows: technical });
    acc.atLeast ||= atLeast;
    acc.count += cause.count;
    acc.dependent += cause.dependent ?? 0;
    acc.months.push(month);
    for (const cell of cause.cells ?? []) {
      const key = `${String(month)}|${String(cell.tableInstanceId)}|${cell.rowKey}|${cell.columnCode ?? ''}`;
      if (!acc.cells.has(key)) acc.cells.set(key, { cell, month });
    }
    for (const subject of cause.subjects) acc.subjects.add(subject);
    for (const indicator of cause.indicators) acc.indicators.add(indicator);
    for (const name of cause.tables) acc.tables.add(name);
    if (cause.kind === 'unmatched') {
      for (const hint of technical.hints) {
        for (const option of hint.options) {
          const code = option.filter((value) => value.length > 0).join(' · ');
          if (code.length > 0) acc.allowed.add(code);
        }
      }
    }
    calc.set(id, acc);
  };

  const byCode = new Map(tables.map((table) => [tableKey(table.tableCode, copyFieldsOf(table).sheetCopyId), table]));
  const sheetTables = new Map<string, { sheet: SheetInfo; codes: Set<string>; first: DocumentTableDto }>();
  for (const table of tables) {
    const sheet = sheetOfTable(table);
    const known = sheetTables.get(sheet.key) ?? { sheet, codes: new Set<string>(), first: table };
    known.codes.add(tableKey(table.tableCode, copyFieldsOf(table).sheetCopyId));
    sheetTables.set(sheet.key, known);
  }
  /*
   * ✎ integ-issues-freshness AC-0 (human 29.11: "I filled in the required ones, but the errors still hang and wait until
   * I recalculate"): the server returns the problems of the LAST run, and the run starts ~20 s after an edit. A "Missing input" column
   * saved after the run and no longer empty in the grid disappears at once; a row with no such columns left —
   * too. A cell that was cleared (empty again in the grid) is not affected.
   */
  const liveEmpty = new Set<string>();
  for (const live of sources.needsInput) for (const cell of live.cells) liveEmpty.add(calcSavedCellKey(live.tableInstanceId, cell.rowKey, cell.columnCode));
  const calcSaved = sources.calcSaved ?? new Set<string>();
  const lockedMonths = sources.lockedMonths ?? new Set<string>();
  const fresh = (issue: CalculationIssue): CalculationIssue | null => {
    if (calcSaved.size === 0 || issue.kind !== 'MissingInputs') return issue;
    const columns = issue.columns ?? [];
    const table = byCode.get(tableKey(issue.tableCode, issue.sheetCopyId ?? null));
    if (columns.length === 0 || table === undefined) return issue;
    const resolved = (code: string): boolean => {
      const key = calcSavedCellKey(table.tableInstanceId, issue.rowKey, code);
      return calcSaved.has(key) && !liveEmpty.has(key);
    };
    const remaining = columns.filter((column) => !resolved(column.code));
    if (remaining.length === columns.length) return issue;

    return remaining.length === 0 ? null : { ...issue, columns: remaining };
  };
  for (const month of sources.calc) {
    const rows = month.rows;
    // Source causes — document-month level.
    if ((rows.sourceIssues?.length ?? 0) > 0) {
      // Technical data of a source cause — only its rows (the same cause key as in `buildIssueCauses`).
      const byCause = new Map<string, typeof rows.sourceIssues>();
      for (const issue of rows.sourceIssues ?? []) {
        const key = buildIssueCauses({ ...emptyRows, sourceIssues: [issue] }, tables)[0]?.key ?? '';
        byCause.set(key, [...(byCause.get(key) ?? []), issue]);
      }
      for (const cause of buildIssueCauses({ ...emptyRows, sourceIssues: rows.sourceIssues ?? [] }, tables)) {
        accumulate(null, cause, month.periodKey, undefined, { ...emptyRows, sourceIssues: byCause.get(cause.key) ?? [] });
      }
    }
    for (const { sheet, codes, first } of sheetTables.values()) {
      const own = <T extends { readonly tableCode: string; readonly sheetCopyId?: number | null }>(list: readonly T[]): T[] =>
        list.filter((item) => codes.has(tableKey(item.tableCode, item.sheetCopyId ?? null)));
      // ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-2): a calculation step that failed in a row whose cell already has its OWN formula
      // error (same month: `rows` — one month) — the same cause: the row is both a "formula" and a "step not executed".
      const formulaRows = new Set(
        own(rows.formulaErrors)
          .filter((error) => error.kind === 'Error')
          .map((error) => `${tableKey(error.tableCode, error.sheetCopyId ?? null)}|${error.rowKey}`),
      );
      const sheetRows: UnmatchedRows = {
        issues: own(rows.issues)
          .filter(isPersonFacingIssue)
          .filter((issue) => issue.kind !== 'StepError' || !formulaRows.has(`${tableKey(issue.tableCode, issue.sheetCopyId ?? null)}|${issue.rowKey}`))
          .filter((issue) => {
            if (lockedMonths.size === 0) return true;
            const table = byCode.get(tableKey(issue.tableCode, issue.sheetCopyId ?? null));
            return !isLockedMissingInput(issue, table?.tableDefId, month.periodKey, lockedMonths);
          })
          .flatMap((issue) => {
            const shown = fresh(issue);
            return shown === null ? [] : [shown];
          })
          .filter((issue) => {
          if (ConsequenceExempt.has(issue.kind)) return true;
          const table = byCode.get(tableKey(issue.tableCode, issue.sheetCopyId ?? null));
          if (table === undefined) return true;
          const consequence =
            requiredRows.has(requiredRowKey(table.tableInstanceId, issue.rowKey, null)) ||
            (sources.yearLayout && requiredRows.has(requiredRowKey(table.tableInstanceId, issue.rowKey, month.periodKey)));
          if (consequence) absorbedRows.add(`${String(table.tableInstanceId)}|${issue.rowKey}`);
          return !consequence;
        }),
        hints: own(rows.hints),
        formulaErrors: own(rows.formulaErrors),
        finishedAt: null,
        sourceIssues: [],
      };
      if (sheetRows.issues.length === 0 && sheetRows.formulaErrors.length === 0) continue;
      const truncated = formulaErrorsTruncated(rows);
      for (const cause of buildIssueCauses(sheetRows, tables)) {
        accumulate(sheet, cause, month.periodKey, first, causeRows(sheetRows, cause, byInstance), truncated && cause.unit === 'cells');
      }
    }
  }
  for (const [id, acc] of calc) {
    const { cause, sheet } = acc;
    // The entry belongs to the first month of the year only because the value is worked out there; every month shows it.
    const ofYear = ['yearHeld', 'yearHeldMethodology', 'yearOutdated', 'yearMissing', 'yearNumber'].includes(cause.kind);
    const months = ofYear ? '' : monthsLabel(acc.months);
    const severity: IssueSeverity =
      cause.kind === 'formula' ||
      cause.kind === 'sourceDocument' ||
      cause.kind === 'sourceNotApproved' ||
      cause.kind === 'sourceProjectMissing' ||
      cause.kind === 'sourceOutdated' ||
      cause.kind === 'blocked' ||
      cause.kind === 'stepError'
        ? 'error'
        : 'warning';
    const entries = [...acc.cells.values()].map(({ cell, month }): IssueEntry => {
      const table = byInstance.get(cell.tableInstanceId);
      return {
        key: `${String(month)}:${String(cell.tableInstanceId)}:${cell.rowKey}:${cell.columnCode ?? ''}`,
        where: joinWhere([
          atLineStart(names.rowName(cell.tableInstanceId, cell.rowKey, cell.rowNumber)),
          cell.columnCode === null || cause.unit === 'rows' ? null : names.columnName(cell.tableInstanceId, cell.columnCode),
          acc.tables.size > 1 && table !== undefined ? tableName(table) : null,
          !ofYear && (sources.yearLayout || new Set(acc.months).size > 1) ? monthLabel(month) : null,
        ]),
        text: null,
        target: {
          type: 'cell',
          tableInstanceId: cell.tableInstanceId,
          rowKey: cell.rowKey,
          columnCode: cell.columnCode,
          ...(table !== undefined && isByMonth(table) ? { periodKey: month } : {}),
        },
        pending: false,
      };
    });
    const firstCell: IssueTarget | null = cause.target === null ? (entries[0]?.target ?? null) : { type: 'cell', ...cause.target };
    const source = cause.source;
    const sourceTarget: IssueTarget | null =
      source !== undefined && source.documentId !== null ? { type: 'source', documentId: source.documentId, periodKey: source.periodKey } : null;
    // ✎ fx-source-stream-ambiguous-text: an ambiguous condition — the cause is in the row formula, so go to the row first.
    const sourceFirst = source !== undefined && cause.kind !== 'sourceAmbiguous';
    const target: IssueTarget | null =
      cause.kind === 'sourceDocument'
        ? { type: 'sourceDocument', periodKey: Math.min(...acc.months), templateCode: cause.sourceTemplateCode ?? null }
        : sourceFirst
          ? (sourceTarget ?? firstCell)
          : (firstCell ?? sourceTarget);
    const text = calcText(cause.kind, {
      months,
      subjects: namesOf([...acc.subjects]),
      indicators: namesOf([...acc.indicators]),
      allowed: allowedCodesOf(acc.allowed),
      cause: cause.kind === 'formula' ? calcErrorCause(cause.errorCode ?? '') : '',
      changedData: (source?.sourceChangedAt ?? null) !== null,
      sheets: (source?.approvedSheets ?? []).join(', '),
      heldMonths: [...acc.subjects].join(', '),
    });
    const tableNames = [...acc.tables];
    items.push({
      id: `calc:${id}`,
      sheetKey: sheet?.key ?? null,
      sheetName: sheet?.name ?? '',
      sheetKeys:
        sheet === null
          ? [
              ...new Set(
                [...acc.cells.values()].flatMap(({ cell }) => {
                  const owner = byInstance.get(cell.tableInstanceId);
                  return owner === undefined ? [] : [sheetOfTable(owner).key];
                }),
              ),
            ]
          : [sheet.key],
      kind: sheet === null ? 'source' : 'calc',
      severity,
      problem: text.problem,
      where:
        sheet === null
          ? joinWhere([source?.label ?? t('inspector.issues.calc.sourceHidden'), months])
          : joinWhere([tableNames.length === 1 ? tableNames[0]!.split(' · ').slice(-1)[0] : t('inspector.issues.tables', { count: tableNames.length }), months]),
      why: text.why,
      // ✎ P-1204-ISSUES-FINAL (AC-3): counter = the number in "Show N places" (the cause's own cells); not-updated dependents — separately.
      count: cause.unit === 'cells' ? acc.count - acc.dependent : acc.count,
      dependent: acc.dependent,
      unit: cause.unit,
      atLeast: acc.atLeast,
      entries,
      target: cause.kind === 'sourceOutdated' ? null : target,
      targetLabel: cause.kind === 'sourceOutdated' ? 'recalculate' : cause.kind === 'sourceDocument' || target?.type === 'source' ? 'openSource' : 'goTo',
      secondary: cause.kind === 'sourceDocument' ? firstCell : cause.kind === 'sourceOutdated' ? sourceTarget : null,
      details: [
        // ✎ docvalue-missing-message: a known cause (no HSE400 composition) — a human-readable line, the code stays technical.
        ...(cause.kind === 'sourceDocument' && cause.errorCode === '#N/A' ? [calcErrorCause(cause.errorCode)] : []),
        ...(cause.errorCode === null ? [] : [t('inspector.issues.errorCode', { code: cause.errorCode })]),
        ...(tableNames.length > 1 ? [tableNames.join(', ')] : []),
      ],
      calcMonths: [...new Set(acc.months)].sort((a, b) => a - b),
      technical: acc.technical,
      causeKind: cause.kind,
      tableDefId: acc.tables.size === 1 ? (acc.firstTable?.tableDefId ?? null) : null,
      periods: sources.yearLayout && !ofYear ? [...new Set(acc.months)].sort((a, b) => a - b) : [],
      focusKeys: [],
      order: order(sheet, sheet === null ? 'source' : 'calc', severity, acc.firstTable),
    });
  }

  // ── 4. Rows with a lost reference (grids) ──────────────────────────────────────────────────────────────
  for (const table of sources.attention) {
    if (table.periodKey !== sources.periodKey) continue;
    // ✎ F13-p210: a validation warning on a row is already a validation item above.
    const rows = table.rows.filter((row) => row.severity !== 'Warning');
    const dto = byInstance.get(table.tableInstanceId);
    if (dto === undefined) continue;
    const sheet = sheetOfTable(dto);
    // ⛔ Half a list must not look like a whole one, and an empty one not like "no problems".
    if (table.lostUnread === true) {
      items.push({
        id: `link-unread:${String(table.tableInstanceId)}`,
        sheetKey: sheet.key,
        sheetName: sheet.name,
        kind: 'link',
        severity: 'warning',
        problem: t('inspector.issues.link.unread'),
        where: tableName(dto),
        why: t('inspector.issues.link.unreadWhy'),
        count: 1,
        unit: 'issues',
        atLeast: false,
        entries: [],
        target: null,
        targetLabel: 'goTo',
        secondary: null,
        details: [],
        calcMonths: [],
        technical: [],
        causeKind: null,
        tableDefId: dto.tableDefId,
        periods: [],
        focusKeys: [],
        order: order(sheet, 'link', 'warning', dto),
      });
    }
    if (rows.length === 0) continue;
    const unlisted = unlistedLostRows(table);
    const entries = rows.map((row): IssueEntry => ({
      key: row.key,
      where: atLineStart(row.rowLabel || rowKeyText(row.rowKey, row.rowOrdinal)),
      text: row.reason,
      target: { type: 'cell', tableInstanceId: table.tableInstanceId, rowKey: row.rowKey, columnCode: null },
      pending: false,
      focusKey: row.key,
    }));
    items.push({
      id: `link:${String(table.tableInstanceId)}`,
      sheetKey: sheet.key,
      sheetName: sheet.name,
      kind: 'link',
      severity: 'error',
      problem: t('inspector.issues.link.problem'),
      where: tableName(dto),
      why: rows.length + unlisted === 1 ? rows[0]!.reason : t('inspector.issues.link.why'),
      count: entries.length + unlisted,
      unit: 'rows',
      atLeast: false,
      entries,
      target: entries[0]?.target ?? null,
      targetLabel: 'goTo',
      secondary: null,
      details: unlisted === 0 ? [] : [t('inspector.issues.link.firstListed', { listed: entries.length, count: entries.length + unlisted })],
      calcMonths: [],
      technical: [],
      causeKind: null,
      tableDefId: dto.tableDefId,
      periods: [],
      focusKeys: entries.map((entry) => entry.key),
      order: order(sheet, 'link', 'error', dto),
    });
  }

  // ── 5. Document-level submission gates (✎ P-1204-ISSUES-FINAL, issues-dedup-gates AC-0/1) ─────────────────────────
  // A gate is the same thing the live items already said (source month → source cause; orphans → grid rows): "one cause —
  // one element". Only gates WITHOUT a live item remain — with their own kind, "why" text and target (HSE400).
  // "Recalculation in progress" is not an item but a state (`calcState: 'pending'`): no action, it passes by itself.
  let recalcPending = false;
  const liveCause = (cause: IssueCauseKind, period: number): boolean =>
    items.some((item) => item.causeKind === cause && (item.calcMonths.length === 0 || item.calcMonths.includes(period)));
  const hasLinkItem = items.some((item) => item.kind === 'link' && item.entries.length > 0);
  const gateGroups = new Map<GateKind, ValidationFindingDto[]>();
  for (const { gate, finding } of gates) {
    const period = finding.periodKey ?? sources.periodKey;
    if (gate === 'recalcPending') {
      recalcPending = true;
      continue;
    }
    if ((gate === 'sourceMonth' || gate === 'sourceMonthHidden') && liveCause('sourceNotApproved', period)) continue;
    if (gate === 'sourceOutdated' && liveCause('sourceOutdated', period)) continue;
    if (gate === 'sourceProject' && liveCause('sourceProjectMissing', period)) continue;
    if (gate === 'orphans' && hasLinkItem) continue;
    gateGroups.set(gate, [...(gateGroups.get(gate) ?? []), finding]);
  }
  for (const [gate, findings] of gateGroups) {
    const first = findings[0]!;
    const severity: IssueSeverity = first.severity === 'Error' ? 'error' : 'warning';
    const kind: IssueKind = gate === 'orphans' ? 'link' : gate === 'other' || gate === 'recalcOverdue' ? 'gate' : 'source';
    const sourceGate = gate === 'sourceMonth' || gate === 'sourceProject';
    const periods = uniqueSorted(findings.map((finding) => finding.periodKey ?? sources.periodKey));
    const entries = findings.map((finding, index): IssueEntry => {
      const period = finding.periodKey ?? sources.periodKey;

      return {
        key: `gate:${gate}#${String(index)}`,
        where: sources.yearLayout || findings.length > 1 ? monthLabel(period) : '',
        text: null,
        target: sourceGate ? { type: 'sourceDocument', periodKey: period, templateCode: null } : null,
        pending: false,
      };
    });
    items.push({
      id: `gate:${gate}`,
      sheetKey: null,
      sheetName: '',
      sheetKeys: [],
      kind,
      severity,
      problem: first.message,
      where: sources.yearLayout || periods.length > 1 ? monthsLabel(periods) : '',
      why: gateWhy(gate),
      count: entries.length,
      unit: sourceGate ? 'months' : 'issues',
      atLeast: false,
      entries,
      target: entries[0]?.target ?? null,
      targetLabel: sourceGate ? 'openSource' : gate === 'sourceOutdated' ? 'recalculate' : 'goTo',
      secondary: null,
      details: [],
      calcMonths: [],
      technical: [],
      causeKind: null,
      tableDefId: null,
      periods: sources.yearLayout ? periods : [],
      focusKeys: [],
      order: order(null, kind, severity),
    });
  }

  // ── Values of sources that wait for an approved month ────────────────────────────────────────────
  const waiting = waitingShown(sources.waiting ?? [], tables, monthLabel);
  for (const item of waiting.items) {
    items.push({ ...item, order: order(item.sheetKey === null ? null : (sheets.get(item.sheetKey) ?? null), 'waiting', 'warning') });
  }

  for (const item of [...(sources.retired ?? []), ...(sources.compositions ?? []), ...(sources.approvedMonths ?? []), ...(sources.registryNotes ?? [])]) items.push({ ...item, order: order(null, 'source', 'warning') });

  items.sort((a, b) => a.order - b.order || a.problem.localeCompare(b.problem));

  // D-616: the list of documents does not count these, so the panel does not either.
  const uncounted = new Set([...(sources.retired ?? []), ...(sources.approvedMonths ?? []), ...(sources.registryNotes ?? [])].map((item) => item.id));
  const isNoted = (item: IssueItem): boolean => item.causeKind === 'sourceChanged' || uncounted.has(item.id);

  // One place — nothing to expand: the item itself names the row (and column).
  const located = items.map((item) => {
    const only = item.entries.length === 1 ? item.entries[0] : undefined;
    const placed = only === undefined || only.where.length === 0 ? item : { ...item, where: joinWhere([item.where, only.where]) };
    return placed.kind === 'required' && absorbsCalc(placed, absorbedRows) && templateRequired.has(placed.id)
      ? { ...placed, why: joinSentences(placed.why, t('inspector.issues.required.notCalculated')) }
      : placed;
  });

  const calcState = recalcPending ? 'pending' : (sources.calcState ?? null);

  return { items: located.filter((item) => !isNoted(item)), noted: located.filter(isNoted), checked: sources.messages !== null, calcState, left: waiting.left, names };
}

/** "Why" of document gates — keys as literals (catalog guard). */
function gateWhy(gate: GateKind): string {
  switch (gate) {
    case 'sourceMonth':
      return t('inspector.issues.why.gateSourceMonth');
    case 'sourceProject':
      return t('inspector.issues.why.gateSourceProject');
    case 'sourceOutdated':
      return t('inspector.issues.calc.sourceOutdated.why');
    case 'orphans':
      return t('inspector.issues.why.gateOrphans');
    case 'recalcOverdue':
      return t('inspector.issues.why.gateOverdue');
    case 'recalcPending':
    case 'sourceMonthHidden':
    case 'hidden':
    case 'other':
      return t('inspector.issues.why.blocksSubmit');
  }
}

/**
 * Kinds of calculation problems that are NOT a consequence of an empty required cell (the row's own cause). `InputsByMonth` is not here: the list of
 * documents knows it only as a missing input, and both must show one number; it is named once the cell is filled.
 */
const ConsequenceExempt: ReadonlySet<string> = new Set(['StepError', 'RowInactive', 'YearResultHeld', 'YearResultMissing', 'YearResultOutdated']);

/** Whether the required-value item absorbs the rows not included in calculation (keys `"{instance}|{row}"`). */
function absorbsCalc(item: IssueItem, absorbed: ReadonlySet<string>): boolean {
  return item.entries.some((entry) => {
    const target = entry.target;
    if (target === null) return false;
    if (target.type === 'cell') return absorbed.has(`${String(target.tableInstanceId)}|${target.rowKey}`);
    return false;
  }) || item.entries.some((entry) => entry.finding !== undefined && absorbedByFinding(entry.finding, absorbed));
}

function absorbedByFinding(finding: ValidationFindingDto, absorbed: ReadonlySet<string>): boolean {
  if (finding.rowKey === null) return false;
  const suffix = `|${finding.rowKey}`;
  for (const key of absorbed) if (key.endsWith(suffix)) return true;
  return false;
}

function joinSentences(first: string | null, second: string): string {
  return first === null || first.length === 0 ? second : `${first} ${second}`;
}

/**
 * Why the value is required — THE SAME explanation as in the live grid list (`needsInputHint`): template — "without it the
 * sheet cannot be submitted"; methodology input — the named methodology and "the row is not calculated". The item does not change wording when a
 * validation finding replaces the live list.
 */
function requiredWhy(finding: ValidationFindingDto): string {
  if (finding.ruleCode === 'ECR-CELL-0422') return t('grid.needsInput.hintTemplate');

  return needsInputHint({
    rowKey: finding.rowKey ?? '',
    columnCode: finding.columnCode ?? '',
    level: finding.severity === 'Error' ? 'block' : 'warn',
    source: 'methodology',
    methodologies: finding.methodologies ?? [],
    rowIndex: 0,
    columnIndex: 0,
  });
}

/**
 * ✎ integ-issues-stale-consistency AC-2: the "why" of the submission refusal `ECR-SUB-4221` — by refusal kind, not one text.
 * A "results are stale" finding (on a sheet table, `tableDefId ≠ 0`) is explained by its own text; "hidden"
 * (`hiddenIssues`, `tableDefId = 0`) — as before.
 * ✎ P-1204-ISSUES-FINAL: the kind — by the response `messageKey` (`isStaleResults`); for a result saved before the fix (no key),
 * the refusal shape remains (on a table, no row and column).
 */
export function submitBlockedWhy(isStaleResults: boolean, translate: (key: string) => string = t, neverCalculated = false): string {
  if (neverCalculated) return translate('inspector.issues.why.neverCalculated');
  return translate(isStaleResults ? 'inspector.issues.why.staleResults' : 'inspector.issues.why.hidden');
}

/** Months of findings (year — the run's `periodKey`), without repeats, ascending. */
function periodsOf(findings: readonly ValidationFindingDto[]): number[] {
  return uniqueSorted(findings.map((finding) => finding.periodKey ?? null));
}

function uniqueSorted(values: readonly (number | null)[]): number[] {
  return [...new Set(values.filter((value): value is number => value !== null))].sort((a, b) => a - b);
}

/**
 * Rows of the B78 panel of just ONE cause: its formula-error cells (causes "formula", HSE400, "not updated") or its
 * rows (row causes) — so the item's "Details" show the formulas, codes and steps of exactly this one, not the whole month.
 */
function causeRows(rows: UnmatchedRows, cause: IssueCause, byInstance: ReadonlyMap<number, DocumentTableDto>): UnmatchedRows {
  const cells = new Set<string>();
  const rowsOf = new Set<string>();
  for (const cell of cause.cells ?? []) {
    const table = byInstance.get(cell.tableInstanceId);
    if (table === undefined) continue;
    const key = tableKey(table.tableCode, table.sheetCopyId ?? null);
    cells.add(`${key}|${cell.rowKey}|${cell.columnCode ?? ''}`);
    rowsOf.add(`${key}|${cell.rowKey}`);
  }
  const cellsKind = cause.unit === 'cells';

  return {
    ...rows,
    formulaErrors: cellsKind
      ? rows.formulaErrors.filter((error) => cells.has(`${tableKey(error.tableCode, error.sheetCopyId ?? null)}|${error.rowKey}|${error.columnCode}`))
      : [],
    formulaErrorTotal: 0,
    truncatedFormulaErrors: false,
    issues: cellsKind ? [] : rows.issues.filter((issue) => rowsOf.has(`${tableKey(issue.tableCode, issue.sheetCopyId ?? null)}|${issue.rowKey}`)),
    sourceIssues: [],
  };
}

const emptyRows: UnmatchedRows = { issues: [], hints: [], formulaErrors: [], finishedAt: null, sourceIssues: [] };

/** How many allowed codes to name in the text (the rest — "…"). */
const AllowedCodesShown = 8;

function allowedCodesOf(allowed: ReadonlySet<string>): string {
  const sorted = [...allowed].sort((a, b) => a.localeCompare(b));
  const shown = sorted.slice(0, AllowedCodesShown).join(', ');

  return sorted.length > AllowedCodesShown ? `${shown}, …` : shown;
}

/** WHAT and WHY of a calculation cause — keys as literals (catalog guard). */
function calcText(
  kind: IssueCauseKind,
  params: { months: string; subjects: string; indicators: string; allowed: string; cause: string; changedData: boolean; sheets: string; heldMonths: string },
): { problem: string; why: string } {
  switch (kind) {
    case 'sourceProjectMissing':
      return {
        problem: t('inspector.issues.calc.sourceProjectMissing.problem', { months: params.months }),
        why: t('inspector.issues.calc.sourceProjectMissing.why'),
      };
    case 'sourceNotApproved':
      return { problem: t('inspector.issues.calc.sourceNotApproved.problem', { months: params.months }), why: t('inspector.issues.calc.sourceNotApproved.why') };
    case 'sourceChanged':
      if (params.sheets.length > 0) {
        return {
          problem: t('inspector.issues.calc.sourceChangedSheet.problem', { months: params.months, sheets: params.sheets }),
          why: t('inspector.issues.calc.sourceChangedSheet.why'),
        };
      }
      return params.changedData
        ? { problem: t('inspector.issues.calc.sourceChangedData.problem', { months: params.months }), why: t('inspector.issues.calc.sourceChanged.why') }
        : { problem: t('inspector.issues.calc.sourceChanged.problem', { months: params.months }), why: t('inspector.issues.calc.sourceChanged.why') };
    case 'sourceOutdated':
      return { problem: t('inspector.issues.calc.sourceOutdated.problem', { months: params.months }), why: t('inspector.issues.calc.sourceOutdated.why') };
    case 'sourceOutdatedClosed':
      return { problem: t('inspector.issues.calc.sourceOutdatedClosed.problem', { months: params.months }), why: t('inspector.issues.calc.sourceOutdatedClosed.why') };
    case 'sourceEmptyMonth':
      return { problem: t('inspector.issues.calc.sourceEmptyMonth.problem', { months: params.months }), why: t('inspector.issues.calc.sourceEmptyMonth.why') };
    case 'sourceAmbiguous':
      return { problem: t('inspector.issues.calc.sourceAmbiguous.problem', { months: params.months }), why: t('inspector.issues.calc.sourceAmbiguous.why') };
    case 'sourceOther':
      return { problem: t('inspector.issues.calc.sourceOther.problem', { months: params.months }), why: t('inspector.issues.calc.sourceOther.why') };
    case 'sourceDocument':
      return {
        problem: t('inspector.issues.calc.hse400.problem', { months: params.months }),
        why: params.subjects.length > 0 ? t('inspector.issues.calc.hse400.whyFuels', { fuels: params.subjects }) : t('inspector.issues.calc.hse400.why'),
      };
    case 'formula':
      return {
        problem: t('inspector.issues.calc.formula.problem', { cause: params.cause }),
        why: params.indicators.length > 0 ? t('inspector.issues.calc.formula.whyIndicators', { indicators: params.indicators }) : t('inspector.issues.calc.formula.why'),
      };
    case 'notCalculated':
      return { problem: t('inspector.issues.calc.notCalculated.problem'), why: t('inspector.issues.calc.notCalculated.why') };
    case 'yearNumber':
      return { problem: t('inspector.issues.calc.yearNumber.problem'), why: t('inspector.issues.calc.yearNumber.why') };
    case 'approvedNumber':
      return { problem: t('inspector.issues.calc.approvedNumber.problem'), why: t('inspector.issues.calc.approvedNumber.why') };
    case 'blocked':
      return { problem: t('inspector.issues.calc.blocked.problem'), why: t('inspector.issues.calc.blocked.why') };
    case 'missingInputs':
      return {
        problem: t('inspector.issues.calc.missingInputs.problem'),
        why: params.indicators.length > 0 ? t('inspector.issues.calc.missingInputs.whyColumns', { columns: params.indicators }) : t('inspector.issues.calc.missingInputs.why'),
      };
    case 'inputsByMonth':
      return {
        problem: t('inspector.issues.calc.inputsByMonth.problem'),
        why:
          params.indicators.length > 0
            ? t('inspector.issues.calc.inputsByMonth.whyColumns', { columns: params.indicators })
            : t('inspector.issues.calc.inputsByMonth.why'),
      };
    case 'rejected':
      return { problem: t('inspector.issues.calc.rejected.problem'), why: t('inspector.issues.calc.rejected.why') };
    case 'unmatched':
      return {
        problem: t('inspector.issues.calc.unmatched.problem'),
        why: params.allowed.length > 0 ? t('inspector.issues.calc.unmatched.whyCodes', { codes: params.allowed }) : t('inspector.issues.calc.unmatched.why'),
      };
    case 'stepError':
      return { problem: t('inspector.issues.calc.stepError.problem'), why: t('inspector.issues.calc.stepError.why') };
    case 'yearHeld':
    case 'yearHeldMethodology':
      return {
        problem: t('inspector.issues.calc.yearHeld.problem', { columns: params.indicators }),
        why:
          params.heldMonths.length === 0
            ? t('inspector.issues.calc.yearHeld.whyReleased')
            : kind === 'yearHeldMethodology'
              ? t('inspector.issues.calc.yearHeld.whyMethodology', { months: params.heldMonths })
              : t('inspector.issues.calc.yearHeld.why', { months: params.heldMonths }),
      };
    case 'yearOutdated':
      return {
        problem: t('inspector.issues.calc.yearHeld.problem', { columns: params.indicators }),
        why: t('inspector.issues.calc.yearOutdated.why', { months: params.heldMonths }),
      };
    case 'yearMissing':
      return {
        problem: t('inspector.issues.calc.yearMissing.problem', { columns: params.indicators }),
        why: t('inspector.issues.calc.yearMissing.why', { months: params.heldMonths }),
      };
    case 'inactive':
      return { problem: '', why: '' };
  }
}

/** Counters: for a sheet (its items + document level) and for the document. */
export interface IssueTotals {
  readonly sheet: number;
  readonly document: number;
  readonly sheetErrors: number;
  readonly documentErrors: number;
}

/** Whether to show an item in "This sheet": a sheet item — on its own; sources — only on sheets of affected rows (unknown — on all). */
export function issueOnSheet(item: Pick<IssueItem, 'sheetKey' | 'sheetKeys'>, activeSheet: string | null): boolean {
  if (item.sheetKey !== null) return item.sheetKey === activeSheet;
  const keys = item.sheetKeys ?? [];

  return keys.length === 0 || (activeSheet !== null && keys.includes(activeSheet));
}

/** How many errors and warnings in one area. */
export interface IssueCounts {
  readonly errors: number;
  readonly warnings: number;
}

/**
 * ✎ fx-issues-counters-1215 (human, live b74: toast "24 error(s)", button "0 · 49", "This sheet (0)" and a red "!" without
 * explanation on one screen): ONE count for the validation toast, the Issues button, the tabs and the header "!" — with an explicit area
 * (`sheet` — items of the active sheet by `issueOnSheet`, `document` — the whole document) and level. Each display names its
 * area, so the numbers do not contradict each other.
 */
export interface IssueSummary {
  readonly sheet: IssueCounts;
  readonly document: IssueCounts;
}

export function issueSummary(issues: DocumentIssues, activeSheet: string | null): IssueSummary {
  const sheet = { errors: 0, warnings: 0 };
  const document = { errors: 0, warnings: 0 };
  for (const item of issues.items) {
    const field = item.severity === 'error' ? 'errors' : 'warnings';
    document[field] += item.count;
    if (issueOnSheet(item, activeSheet)) sheet[field] += item.count;
  }

  return { sheet, document };
}

/**
 * F361: the issues of ONE table, for its Info and the navigator: the same items and the same numbers as in the list, so they cannot say
 * something else. An item spread over several tables gives each table its own places.
 */
export function issueTableCounts(issues: DocumentIssues, table: DocumentTableDto): IssueCounts {
  const counts = { errors: 0, warnings: 0 };
  const sheetKey = sheetTabKey(table.sheetCode, copyFieldsOf(table).sheetCopyId);
  for (const item of issues.items) {
    const cells = item.entries.filter((entry) => !entry.pending).flatMap((entry) => (entry.target?.type === 'cell' ? [entry.target] : []));
    const own = cells.filter((cell) => cell.tableInstanceId === table.tableInstanceId).length;
    // A calculation cause without cells names no table: its `tableDefId` is only the first table of the sheet.
    const whole = cells.length > 0 ? own === cells.length : item.kind !== 'calc' && item.tableDefId === table.tableDefId && item.sheetKey === sheetKey;
    counts[item.severity === 'error' ? 'errors' : 'warnings'] += whole ? item.count : own;
  }

  return counts;
}

export function issueTotals(issues: DocumentIssues, activeSheet: string | null): IssueTotals {
  const { sheet, document } = issueSummary(issues, activeSheet);

  return {
    sheet: sheet.errors + sheet.warnings,
    document: document.errors + document.warnings,
    sheetErrors: sheet.errors,
    documentErrors: document.errors,
  };
}

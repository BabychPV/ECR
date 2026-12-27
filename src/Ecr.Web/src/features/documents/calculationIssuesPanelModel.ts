import type { DocumentTableDto } from '@/api/types';
import type { SourceIssue } from '@/features/calculationIssues/api';
import { copyFieldsOf } from '@/features/documents/sheetCopies/sheetCopyTypes';
import { isApprovedNumber, isNotCalculated, isYearNumber } from '@/features/grid/calcError';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { localized } from '@/shared/i18n/localized';
import type { UnmatchedRows } from './useUnmatchedRows';
import { representedFormulaCells } from './yearIssuesByMonth';
import { formatMonthName } from '@/shared/format/period';
import { groupRowCount, groupUnmatchedRows } from './unmatchedRowsModel';

/**
 * ✎ B78 (human 13.11: "not user friendly, too much text"): the CAUSE of a calculation issue — one panel row instead of
 * a list of cells.
 *
 * - `sourceDocument` — the formula reads the source template's document (the server named `sourceTemplateCode`), but there is no value:
 *   the action "Open HSE400" leads to the document of EXACTLY this template (✎ no-hardcode PR11, review L #1286);
 * - `formula` — another own formula error, grouped by code and the formula's reference list (or column);
 * - `blocked` — "not updated" because of an error whose root is not shown in the list (another period, closed source);
 * - `unmatched` / `rejected` / `missingInputs` — rows not included in the calculation (the former "Some rows…" banner);
 * - B66: `stepError` — a row's methodology step failed (`#VALUE`, `#ARG`…); `inactive` — rows filtered out by the activity filter
 *   (D-425), count only.
 * - ✎ B80 N4: `sourceNotApproved` / `sourceChanged` / `sourceOther` — months of the HSE400 source (`sourceIssues`): not
 *   approved, changed after this month was approved, another kind (unknown to the client).
 * - ✎ hse400-direct-ref AC-4 (P-1130-HSE400-NOSRC): `sourceProjectMissing` — Land reads HSE400 directly (`DOCVALUE`), and
 *   its project has no HSE400 for the year (`SourceProjectMissing`): there is no data,
 *   submission is blocked.
 * - ✎ land-gas-silent-zero: `sourceEmptyMonth` — HSE400 has only zeros entered for the month (no gas composition), and the rows
 *   were calculated on it (`SourceMonthEmpty`); does not block submission, the rows are in `cells`.
 * - ✎ fx-source-stream-ambiguous-text: `sourceAmbiguous` — the source month has no composition, and the row formula picks the source
 *   table by a condition from which the stream cannot be derived unambiguously (`SourceStreamAmbiguous`): the cause is in the formula/methodology, not in
 *   the source document; does not block submission, the rows are in `cells`.
 */
export type IssueCauseKind =
  | 'sourceProjectMissing'
  | 'sourceEmptyMonth'
  | 'sourceAmbiguous'
  | 'sourceNotApproved'
  | 'sourceChanged'
  /** A month not approved yet was calculated from source data that has changed since: recalculate it. */
  | 'sourceOutdated'
  /** The same in a closed month after the end of the project window: it cannot be recalculated until somebody opens it. */
  | 'sourceOutdatedClosed'
  | 'sourceOther'
  | 'sourceDocument'
  | 'formula'
  | 'blocked'
  /** A number of an approved month that would be another one today: a warning, the number stays. */
  | 'approvedNumber'
  /** An empty cell of an approved month: the number would come today, but it did not exist when the month was approved. */
  | 'notCalculated'
  /** A number all months share stays because some of them are approved; today it would be another one. */
  | 'yearNumber'
  | 'unmatched'
  | 'rejected'
  | 'missingInputs'
  /** One value is asked for an input that is kept by month, in a period of several months. */
  | 'inputsByMonth'
  | 'stepError'
  /** One value for the whole year was not renewed: an approved month shows it. */
  | 'yearHeld'
  | 'yearHeldMethodology'
  /** Rows added after the first month was approved have no result of the year. */
  | 'yearMissing'
  /** One value for the whole year stays, because an approved month shows it, and data of another month changed after its calculation. */
  | 'yearOutdated'
  | 'inactive';

/** Where "Show cells/rows" leads: the first cell of the cause in the grid. */
export interface IssueTarget {
  readonly tableInstanceId: number;
  readonly rowKey: string;
  readonly columnCode: string | null;
}

/**
 * ✎ B80 N4: the source document of a `source*` cause. The reader cannot open the source — `documentId`, `label` and
 * `sourceApprovedAt` are empty (the server does not return them): no name, no link, no source date.
 */
export interface IssueSource {
  readonly documentId: number | null;
  /** The first (earliest) month of the source `yyyyMM` — where "Open HSE400" leads. */
  readonly periodKey: number;
  /** "<project code> · <document key>". */
  readonly label: string | null;
  /** Dates of the first month: when the source was approved and when — the consumer month (UTC). */
  readonly sourceApprovedAt: string | null;
  readonly approvedAt: string | null;
  /**
   * ✎ F5-R (D-570): the `Any` link — when (latest in the group) the source month's data was changed after this month was approved;
   * `null` — the cause is `ApprovedOnly` (source approval) or not `sourceChanged`.
   */
  readonly sourceChangedAt: string | null;
  /** Names of the approved sheets that hold the older numbers; empty — the cause is about the month as a whole. */
  readonly approvedSheets: readonly string[];
}

/**
 * ✎ D-584 (human 28.11): a cell/row of the cause — for expanding an Issues item into rows ("56 rows" → list) and jumping
 * right there. `columnCode` `null` — the whole row.
 */
export interface IssueCauseCell {
  readonly tableInstanceId: number;
  readonly rowKey: string;
  readonly rowNumber: number | null;
  readonly columnCode: string | null;
}

/** A panel row — one cause. */
export interface IssueCause {
  readonly key: string;
  readonly kind: IssueCauseKind;
  /**
   * Badge: cells (formula errors, with not-updated dependents), rows (not included in the calculation) or months (B80:
   * different consumer months with a source problem).
   */
  readonly count: number;
  /**
   * ✎ P-1204-ISSUES-FINAL (issues-dedup-gates AC-3): how many of `count` are NOT-updated DEPENDENT cells (not own errors):
   * `count − dependent` — the cause's own cells, which "Show N places" shows. None — there are no dependents.
   */
  readonly dependent?: number;
  readonly unit: 'cells' | 'rows' | 'months' | 'issues';
  /** Error code (`formula`) — for the human-readable cause (`calcErrorCause`). */
  readonly errorCode: string | null;
  /** Input values by human names (fuel: "Diesel", not "37") — without repeats, in order of appearance. */
  readonly subjects: readonly string[];
  /** Indicators — headers of the columns with an error. */
  readonly indicators: readonly string[];
  /** Tables ("Sheet · Table"). */
  readonly tables: readonly string[];
  readonly target: IssueTarget | null;
  /** ✎ B80 N4: only for `source*`. */
  readonly source?: IssueSource;
  /** ✎ D-584: cells/rows of the cause (without repeats, in order of appearance); `source*` — empty, except `sourceEmptyMonth`. */
  readonly cells?: readonly IssueCauseCell[];
  /**
   * ✎ no-hardcode PR11 (review L #1286): `sourceDocument` — the source template code named by the server (`sourceTemplateCode`
   * of the error); "Open source" looks for the document of EXACTLY this template. Other causes — `null`/absent.
   */
  readonly sourceTemplateCode?: string | null;
}

/**
 * The formula reads a source template's document (gas composition, etc.). ✎ no-hardcode-templates PR9d (human 14.12: "going forward we
 * must not have hardcode"): the server provides the flag — `sourceTemplateCode` from the formula's `DOCVALUE` edges, not a search for the template code in
 * the formula text.
 */
export function readsSourceDocument(error: { readonly sourceTemplateCode?: string | null }): boolean {
  return error.sourceTemplateCode !== null && error.sourceTemplateCode !== undefined && error.sourceTemplateCode !== '';
}

/** The first reference list the formula looks up a record in (`REGFIND('CODE', …)`); `null` — none. */
export function registryOf(formula: string | null | undefined): string | null {
  if (formula === null || formula === undefined) return null;
  const match = /REGFIND\(\s*'([^']+)'/i.exec(formula);

  return match?.[1] ?? null;
}

/**
 * ✎ B78 F13 P2: reference-list columns from which the formula takes a record FIELD (`REGFIELD([Land_TypeFuel], 'NAME')`): only their
 * values the server substitutes with the record name ("Diesel"). Text lookup-key columns (`REGFIND('…', [TypeOfStreams])`,
 * "Makat Gas - Макатский газ") are not reference-list columns, they do not go into the fuel list.
 */
export function lookupColumnsOf(formula: string | null | undefined): ReadonlySet<string> {
  const columns = new Set<string>();
  if (formula === null || formula === undefined) return columns;
  for (const match of formula.matchAll(/REGFIELD\(\s*\[([^\]]+)\]\s*,/gi)) {
    if (match[1] !== undefined) columns.add(match[1].trim().toLowerCase());
  }

  return columns;
}

/** Input value — the reference-list record name (not the Id, which the server could not name). */
function isLookupName(value: string | null | undefined): value is string {
  return value !== null && value !== undefined && value.trim() !== '' && !/^\d+$/.test(value.trim());
}

function tableKey(tableCode: string, copy: number | null): string {
  return copy === null ? tableCode : `${tableCode}#${String(copy)}`;
}

function tableIndex(tables: readonly DocumentTableDto[]): Map<string, DocumentTableDto> {
  const index = new Map<string, DocumentTableDto>();
  for (const table of tables) index.set(tableKey(table.tableCode, copyFieldsOf(table).sheetCopyId), table);

  return index;
}

function tableTitle(table: DocumentTableDto | undefined, fallback: string): string {
  if (table === undefined) return fallback;
  const name = localized(table.tableNameL10n) || table.tableCode;
  const sheet = localized(table.sheetNameL10n) || table.sheetCode;

  return sheet.length > 0 ? `${sheet} · ${name}` : name;
}

interface Building {
  key: string;
  kind: IssueCauseKind;
  count: number;
  dependent: number;
  unit: 'cells' | 'rows' | 'issues';
  errorCode: string | null;
  subjects: Set<string>;
  indicators: Set<string>;
  tables: Set<string>;
  target: IssueTarget | null;
  cells: Map<string, IssueCauseCell>;
  sourceTemplateCode: string | null;
}

function addCell(cause: Building, cell: IssueCauseCell): void {
  const key = `${String(cell.tableInstanceId)}\u0000${cell.rowKey}\u0000${cell.columnCode ?? ''}`;
  if (!cause.cells.has(key)) cause.cells.set(key, cell);
}

function freeze(cause: Building): IssueCause {
  return {
    key: cause.key,
    kind: cause.kind,
    count: cause.count,
    dependent: cause.dependent,
    unit: cause.unit,
    errorCode: cause.errorCode,
    subjects: [...cause.subjects],
    indicators: [...cause.indicators],
    tables: [...cause.tables],
    target: cause.target,
    cells: [...cause.cells.values()],
    ...(cause.sourceTemplateCode === null ? {} : { sourceTemplateCode: cause.sourceTemplateCode }),
  };
}

/**
 * Panel causes: first formula errors (block submission), then rows outside the calculation.
 *
 * ⚠ The error counter counts CELLS: own error (1) + its not-updated dependents (`dependentCount`); a "not updated" entry
 * with a hidden root — `dependentCount` cells. The row counter counts rows of the `groupUnmatchedRows` groups.
 */
export function buildIssueCauses(rows: UnmatchedRows, tables: readonly DocumentTableDto[]): IssueCause[] {
  const index = tableIndex(tables);
  const causes = new Map<string, Building>();

  const causeOf = (key: string, kind: IssueCauseKind, unit: Building['unit'], errorCode: string | null): Building => {
    let cause = causes.get(key);
    if (cause === undefined) {
      cause = {
        key,
        kind,
        count: 0,
        dependent: 0,
        unit,
        errorCode,
        subjects: new Set(),
        indicators: new Set(),
        tables: new Set(),
        target: null,
        cells: new Map(),
        sourceTemplateCode: null,
      };
      causes.set(key, cause);
    }

    return cause;
  };

  for (const error of rows.formulaErrors) {
    const table = index.get(tableKey(error.tableCode, error.sheetCopyId ?? null));
    let cause: Building;
    if (isNotCalculated(error)) {
      cause = causeOf('notCalculated', 'notCalculated', 'cells', null);
      cause.count += 1;
    } else if (isYearNumber(error)) {
      cause = causeOf('yearNumber', 'yearNumber', 'cells', null);
      cause.count += 1;
    } else if (isApprovedNumber(error)) {
      cause = causeOf('approvedNumber', 'approvedNumber', 'cells', null);
      cause.count += 1;
    } else if (error.kind !== 'Error') {
      cause = causeOf('blocked', 'blocked', 'cells', null);
      cause.count += Math.max(1, error.dependentCount);
      cause.dependent += Math.max(1, error.dependentCount) - 1;
    } else if (readsSourceDocument(error)) {
      // ✎ review L #1286: a cause per source template (code — from the server), not one "hse400" for all.
      const sourceTemplateCode = error.sourceTemplateCode ?? '';
      cause = causeOf(`sourceDocument:${sourceTemplateCode}`, 'sourceDocument', 'cells', error.errorCode);
      cause.sourceTemplateCode = sourceTemplateCode;
      cause.count += 1 + error.dependentCount;
      cause.dependent += error.dependentCount;
    } else {
      const scope = registryOf(error.formula) ?? error.columnCode;
      cause = causeOf(`formula:${error.errorCode}:${scope}`, 'formula', 'cells', error.errorCode);
      cause.count += 1 + error.dependentCount;
      cause.dependent += error.dependentCount;
    }

    if (error.kind === 'Error') {
      // ✎ B78 F13 P2: "fuel" — only inputs from the formula's reference-list columns, by record name; text lookup inputs
      // (Stream / TypeOfFuel / TypeOfStreams) are neither counted nor shown.
      const lookups = lookupColumnsOf(error.formula);
      for (const input of error.inputs ?? []) {
        if (lookups.has(input.columnCode.toLowerCase()) && isLookupName(input.value)) cause.subjects.add(input.value);
      }
    }
    cause.indicators.add(localized(error.columnHeaderL10n) || error.columnCode);
    cause.tables.add(tableTitle(table, error.tableCode));
    if (cause.target === null && table !== undefined) {
      cause.target = { tableInstanceId: table.tableInstanceId, rowKey: error.rowKey, columnCode: error.columnCode };
    }
    if (table !== undefined) {
      addCell(cause, { tableInstanceId: table.tableInstanceId, rowKey: error.rowKey, rowNumber: error.rowNumber, columnCode: error.columnCode });
    }
  }

  for (const group of groupUnmatchedRows(rows.issues, tables, rows.hints)) {
    for (const earlier of [false, true]) {
      const held = group.held.filter((column) => column.earlierMethodology === earlier);
      if (held.length === 0) continue;
      const kind: IssueCauseKind = group.missingYear ? 'yearMissing' : group.outdatedYear ? 'yearOutdated' : earlier ? 'yearHeldMethodology' : 'yearHeld';
      const cause = causeOf(`columns:${kind}`, kind, 'issues', null);
      cause.count += held.length;
      cause.tables.add(group.sheetName.length > 0 ? `${group.sheetName} · ${group.tableName}` : group.tableName);
      const months = new Set(held.flatMap((column) => column.months));
      for (const month of [...months].sort((a, b) => a - b)) cause.subjects.add(formatMonthName(month));
      for (const column of held) {
        cause.indicators.add(column.name);
        if (group.tableInstanceId === null) continue;
        const cell = { tableInstanceId: group.tableInstanceId, rowKey: column.rowKey, columnCode: column.code };
        addCell(cause, { ...cell, rowNumber: null });
        cause.target ??= cell;
      }
    }
    if (group.held.length > 0) continue;
    const kind: IssueCauseKind = group.inactive
      ? 'inactive'
      : group.stepError
        ? 'stepError'
        : group.missingInputs
          ? 'missingInputs'
          : group.inputsByMonth
          ? 'inputsByMonth'
          : group.rejected
            ? 'rejected'
            : 'unmatched';
    const cause = causeOf(`rows:${kind}`, kind, 'rows', null);
    cause.count += groupRowCount(group);
    cause.tables.add(group.sheetName.length > 0 ? `${group.sheetName} · ${group.tableName}` : group.tableName);
    const first = group.rows[0];
    if (group.tableInstanceId !== null && !group.inactive) {
      for (const row of group.rows) {
        // ✎ D-584: what exactly to fill in — names of the missing columns (for the "why" of the Issues item).
        for (const column of row.missingColumns) if (column.column) cause.indicators.add(column.name);
        addCell(cause, {
          tableInstanceId: group.tableInstanceId,
          rowKey: row.rowKey,
          rowNumber: row.rowNumber,
          columnCode: row.missingColumns.find((column) => column.column)?.code ?? null,
        });
      }
    }
    if (cause.target === null && group.tableInstanceId !== null && first !== undefined) {
      cause.target = {
        tableInstanceId: group.tableInstanceId,
        rowKey: first.rowKey,
        columnCode: first.missingColumns.find((column) => column.column)?.code ?? null,
      };
    }
  }

  // ✎ B80 N4: source causes go FIRST: they explain the `sourceDocument` cause (no gas composition because the month is not approved).
  const order: Record<IssueCauseKind, number> = {
    sourceProjectMissing: -1,
    sourceNotApproved: 0,
    sourceChanged: 1,
    sourceOutdated: 1,
    sourceOutdatedClosed: 1,
    sourceEmptyMonth: 2,
    sourceAmbiguous: 3,
    sourceOther: 4,
    sourceDocument: 5,
    formula: 6,
    blocked: 7,
    stepError: 8,
    missingInputs: 9,
    inputsByMonth: 9,
    rejected: 10,
    unmatched: 11,
    yearMissing: 12,
    yearHeld: 12,
    yearHeldMethodology: 12,
    yearOutdated: 12,
    approvedNumber: 12,
    notCalculated: 12,
    yearNumber: 12,
    inactive: 13,
  };

  return [...sourceCauses(rows.sourceIssues ?? [], index), ...[...causes.values()].map(freeze)].sort(
    (a, b) => order[a.kind] - order[b.kind],
  );
}

/** Cause kind by `SourceIssueDto.kind`; an unknown kind — a generic source cause (a new server kind does not break the panel). */
export function sourceKindOf(kind: string): IssueCauseKind {
  if (kind === 'SourceProjectMissing') return 'sourceProjectMissing';
  if (kind === 'SourceMonthNotApproved') return 'sourceNotApproved';
  if (kind === 'SourceChangedAfterApproval') return 'sourceChanged';
  if (kind === 'SourceChangedAfterCalculation') return 'sourceOutdated';
  if (kind === 'SourceChangedInClosedMonth') return 'sourceOutdatedClosed';
  if (kind === 'SourceMonthEmpty') return 'sourceEmptyMonth';
  if (kind === 'SourceStreamAmbiguous') return 'sourceAmbiguous';

  return 'sourceOther';
}

/**
 * ✎ B80 N4: source causes — one per (kind, source document); the counter — DIFFERENT consumer months (`monthNumber`),
 * names — source months in ascending order. A source unavailable to the reader (all source fields `null`) — a separate cause without
 * name, link and source date.
 */
function sourceCauses(issues: readonly SourceIssue[], index: ReadonlyMap<string, DocumentTableDto>): IssueCause[] {
  const groups = new Map<string, SourceIssue[]>();
  for (const issue of issues) {
    // ✎ F5-R: "source data changed" (Any, `sourceChangedAt`) — a cause separate from "source approval changed".
    const variant = (issue.sourceChangedAt ?? null) === null ? '' : ':data';
    // One sheet is approved, not the month: another text, and one that names the sheets, so months with other sheets are another cause.
    const sheets = sheetNamesOf(issue);
    const key = `source:${sourceKindOf(issue.kind)}${sheets.length > 0 ? `:sheets:${sheets.join('|')}` : variant}:${String(issue.sourceDocumentId ?? 'hidden')}`;
    groups.set(key, [...(groups.get(key) ?? []), issue]);
  }

  return [...groups].map(([key, group]) => {
    const sorted = [...group].sort((a, b) => a.sourcePeriodKey - b.sourcePeriodKey);
    const first = sorted[0]!;
    const visible = first.sourceDocumentId !== null;
    const cells = sourceRowCells(sorted, index);
    const label =
      visible && first.sourceDocumentKey !== null
        ? [first.sourceProjectCode, first.sourceDocumentKey].filter((part) => part !== null && part !== '').join(' · ')
        : null;

    return {
      key,
      kind: sourceKindOf(first.kind),
      count: new Set(group.map((issue) => issue.monthNumber)).size,
      unit: 'months',
      errorCode: null,
      subjects: [...new Set(sorted.map((issue) => formatPeriodKey(issue.sourcePeriodKey, issue.sourcePeriodKind ?? undefined) || String(issue.sourcePeriodKey)))],
      indicators: [],
      tables: [...new Set(cells.map(({ table }) => tableTitle(table, table.tableCode)))],
      target: cells[0] === undefined ? null : { tableInstanceId: cells[0].table.tableInstanceId, rowKey: cells[0].rowKey, columnCode: null },
      cells: cells.map(({ table, rowKey }) => ({ tableInstanceId: table.tableInstanceId, rowKey, rowNumber: null, columnCode: null })),
      source: {
        documentId: visible ? first.sourceDocumentId : null,
        periodKey: first.sourcePeriodKey,
        label,
        sourceApprovedAt: visible ? first.sourceApprovedAt : null,
        approvedAt: first.approvedAt,
        sourceChangedAt: latestChange(group),
        approvedSheets: sheetNamesOf(first),
      },
    };
  });
}

/** ✎ land-gas-silent-zero: `SourceMonthEmpty` rows in the page's tables — without repeats (a row of several months counts once). */
function sourceRowCells(
  issues: readonly SourceIssue[],
  index: ReadonlyMap<string, DocumentTableDto>,
): { readonly table: DocumentTableDto; readonly rowKey: string }[] {
  const cells = new Map<string, { table: DocumentTableDto; rowKey: string }>();
  for (const issue of issues) {
    for (const row of issue.rows ?? []) {
      const table = index.get(tableKey(row.tableCode, row.sheetCopyId ?? null));
      if (table !== undefined) cells.set(`${String(table.tableInstanceId)}|${row.rowKey}`, { table, rowKey: row.rowKey });
    }
  }

  return [...cells.values()];
}

function sheetNamesOf(issue: SourceIssue): string[] {
  return (issue.approvedSheets ?? []).map((name) => localized(name)).filter((name) => name.length > 0);
}

/** ✎ F5-R (D-570): the latest source data change among the group's rows (ISO UTC of the same shape — string comparison). */
function latestChange(group: readonly SourceIssue[]): string | null {
  let latest: string | null = null;
  for (const issue of group) {
    const at = issue.sourceChangedAt ?? null;
    if (at !== null && (latest === null || Date.parse(at) > Date.parse(latest))) latest = at;
  }

  return latest;
}

/**
 * ✎ B78 F13 P3-3: the server returns no more than `CalculationIssuesDto.MaxFormulaErrors` entries, and `formulaErrorTotal` —
 * ALL visible cells. Entries cover cells like this: own error — 1 + its not-updated dependents, "not updated" with a
 * hidden root — `dependentCount`. Without a ceiling the sum equals `formulaErrorTotal`; a smaller one — some entries were dropped,
 * and the cause counters are a lower bound ("N+").
 */
export function formulaErrorsTruncated(rows: UnmatchedRows): boolean {
  // ✎ Review M4 (2): the "year" document — truncation is determined by the year's response (`splitIssuesByMonth`), not by month.
  if (rows.truncatedFormulaErrors === true) return true;

  return (rows.formulaErrorTotal ?? 0) > representedFormulaCells(rows.formulaErrors);
}

/** The first `limit` names, comma-separated, and "…" if there are more. */
export function namesOf(names: readonly string[], limit = 3): string {
  const shown = names.slice(0, limit).join(', ');

  return names.length > limit ? `${shown}…` : shown;
}

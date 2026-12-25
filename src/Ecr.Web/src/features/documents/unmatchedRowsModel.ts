import type { DocumentTableDto } from '@/api/types';
import type { ListPart } from '@/shared/ui/listPart';
import type { CalculationIssue, CalculationIssueTableHint } from '@/features/calculationIssues/api';
import { copyFieldsOf } from '@/features/documents/sheetCopies/sheetCopyTypes';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';

/**
 * Selector of the banner above the grid: the "Calculation results" panel leads here with the link "not calculated: N rows" (✎ 10.11).
 * ⚠ Not an `id` on `Alert`: Mantine itself gives the body `<id>-body`, which would override the collapse's `document-unmatched-rows-body`.
 */
// ✎ b14 doc-notices-compact: above the grid there is now a STRIP (`document-calc-strip`, first in document order) — focus goes to its
// "Details"; the month panel stays as a fallback match (it is inside "Technical details").
export const UnmatchedRowsBannerSelector = '[data-testid="document-calc-strip"], [data-testid="document-calc-issues"]';

/** Kind of row problem rejected by the category rule (✎ 10.11, doc 95). */
export const CategoryRuleRejectedKind = 'CategoryRuleRejected';

/** Kind of row problem the rule closed, but the formulas lack inputs — no result at all (AN-164). */
export const MissingInputsKind = 'MissingInputs';

/** B66: the row's methodology output has no result because of an error (`#VALUE`, `#ARG`…) — one problem per row. */
export const StepErrorKind = 'StepError';

/** B66: rows filtered out by the activity filter (D-425) — ONE summary per table with a count (`affectedCount`). */
export const RowInactiveKind = 'RowInactive';

/** A result of the whole year was not renewed, because an approved month shows it — one entry per column (fx-year-result-approved-month). */
export const YearResultHeldKind = 'YearResultHeld';
/** Rows added after the first month of the year was approved have no result of the year; an entry per column, like the held one. */
export const YearResultMissingKind = 'YearResultMissing';

/** A value of the whole year stays, because an approved month shows it, although data of another month changed since; one entry per column. */
export const YearResultOutdatedKind = 'YearResultOutdated';

/** The approved months of a held column: the server gives twelve digits, January first (`001000000000` — March). */
export function heldMonthsOf(digits: string | null | undefined): readonly number[] {
  return [...(digits ?? '')].flatMap((digit, index) => (digit === '1' ? [index + 1] : []));
}

/** Follows the twelve months: the kept value comes from the methodology the column had when it was approved, not from the present one. */
export function heldFromEarlierMethodology(digits: string | null | undefined): boolean {
  return (digits ?? '').endsWith('M');
}

/** A column with one value for the whole year that keeps the approved value. */
export interface HeldColumnRef {
  readonly code: string;
  readonly name: string;
  /** The first row where the new value would differ. */
  readonly rowKey: string;
  readonly months: readonly number[];
  /** The column has another methodology now, or none. */
  readonly earlierMethodology: boolean;
}

/** The column that must be filled in for the row to be calculated. */
export interface MissingColumnRef {
  readonly code: string;
  readonly name: string;
  /**
   * AN-164b: `false` — this is not a table column but a formula input that is not among the columns (the server gives an empty header);
   * the label is "input data "code"", there is no jump to the cell.
   */
  readonly column: boolean;
}

/**
 * ✎ fx-live-b70-meds: the header of a monthly column is "January · Jan": the name and abbreviation of the same word. In the text
 * "Fill in: …" this read as a repeat, so an abbreviation that is the start of the name is dropped ("Running hours (h) · Oct" stays).
 */
export function collapseShortName(name: string): string {
  const match = /^(.+?) · ([^·]+)$/.exec(name);
  if (match === null) return name;
  const [, full = '', short = ''] = match;

  return short.length > 0 && full.toLowerCase().startsWith(short.toLowerCase()) ? full : name;
}

/** AN-164b: columns to fill in without repeated codes; an input outside the columns — by catalog label, not by code. */
function missingColumnsOf(columns: CalculationIssue['columns']): readonly MissingColumnRef[] {
  const seen = new Set<string>();
  const result: MissingColumnRef[] = [];
  for (const column of columns ?? []) {
    const key = column.code.toLowerCase();
    if (seen.has(key)) continue;
    seen.add(key);
    const name = collapseShortName(localized(column.nameL10n));
    result.push(
      name === ''
        ? { code: column.code, name: t('document.missingInputRows.argument', { code: column.code }), column: false }
        : { code: column.code, name, column: true },
    );
  }

  return result;
}

/** One row without a rule (or rejected by the category rule) in a table group. */
export interface UnmatchedRowRef {
  readonly rowKey: string;
  readonly rowNumber: number;
  /** Row values in the hint columns (order of `hint.columns`, `''` — empty); `null` — no hint. */
  readonly currentValues: readonly string[] | null;
  /** ✎ 10.11: the methodology rule that closed the rejected row; `null` — not rejected or unknown. */
  readonly ruleCode: string | null;
  /** ✎ 10.11: empty columns of the rejected row that must be filled in; empty — nothing to name. */
  readonly missingColumns: readonly MissingColumnRef[];
  /**
   * B66: the first output without a result (`step` — the output code), the error code and the number of such outputs (`StepError`).
   * ✎ D-565: `trace` — whether the RUN recorded the steps of the problem's methodology (`Recorded` — the failed step can be opened;
   * `NotRecorded` — tracing was off; `null` — unknown); `methodologyId` — for the jump to the flag;
   * `monthNumber` — the run's month (yearly layout).
   */
  readonly stepError: {
    readonly step: string;
    readonly error: string;
    readonly failedSteps: number;
    readonly trace: TraceState;
    readonly methodologyId: number | null;
    readonly monthNumber: number | null;
  } | null;
}

/** ✎ D-565: whether the run recorded the row's methodology steps. */
export type TraceState = 'Recorded' | 'NotRecorded' | null;

/** ✎ D-565: the methodology whose steps the run did not record (StepError group). */
export interface TraceOffMethodology {
  readonly methodologyId: number;
  readonly code: string | null;
}

function traceStateOf(value: string | null | undefined): TraceState {
  return value === 'Recorded' || value === 'NotRecorded' ? value : null;
}

/** What the table's methodology rules accept (UAT 08.11 b3). */
export interface UnmatchedTableHint {
  /** Names of the columns the rules mention. */
  readonly columns: readonly string[];
  /** Allowed options — already as text ("0903" or "Col A = x · Col B = y" for several columns). */
  readonly options: readonly string[];
  /** Names of the methodologies (the code — only when there is no name). */
  readonly methodologies: readonly string[];
  /**
   * ✎ integ-ms-script-rules: the script condition text from which no rules were derived (not equalities) — an honest "condition not recognized"
   * instead of a list of values; `null` — a list from the rules.
   */
  readonly unrecognizedCondition: string | null;
  /** The options are a part of what the rules allow; `null` - all of them. */
  readonly optionsPart: ListPart | null;
}

/** Rows without a rule of one document table (D14 + AN-69, UAT 08.11 b1). */
export interface UnmatchedTableGroup {
  /** Stable group key: table code + sheet copy. */
  readonly key: string;
  /** Sheet name (copies — their own name); empty — the table is not among the document's tables. */
  readonly sheetName: string;
  /** Table name; without a table in the document — its code. */
  readonly tableName: string;
  /** Table instance for the jump; `null` — the document has no table for this period, nowhere to jump. */
  readonly tableInstanceId: number | null;
  /** Binding methodology (the first known among the group's rows); `null` — unknown. */
  readonly methodologyCode: string | null;
  /** What the rules accept; `null` — the server gave no hint (no rules with the table's columns, or the column is hidden). */
  readonly hint: UnmatchedTableHint | null;
  /** Rows in ascending number order, without repeated keys. */
  readonly rows: readonly UnmatchedRowRef[];
  /**
   * ✎ 10.11: the rule matched the rows but they were not calculated (rejected by the category rule or, since AN-164, without formula
   * inputs), rather than "without a rule": the cause is the rule and the columns that must be filled in.
   */
  readonly rejected: boolean;
  /** AN-164: the rule matched, but the formulas lack inputs (`MissingInputs`); `rejected` is also `true`. */
  readonly missingInputs: boolean;
  /** B66: rows with a methodology step error (`StepError`); the row carries the step and the code. */
  readonly stepError: boolean;
  /**
   * ✎ D-565: StepError group methodologies whose steps the run did NOT record (tracing off) — the panel says about them that
   * the failed step is not visible, and who can turn tracing on. Empty — there are none.
   */
  readonly traceOff: readonly TraceOffMethodology[];
  /**
   * B66: summary of rows filtered out by the activity filter (`RowInactive`): `rows` is empty (we do not show them one by one — in Land this
   * is an exclusion by design), the count — `inactiveCount`.
   */
  readonly inactive: boolean;
  /** B66: how many table rows were filtered out by the activity filter; 0 — not a summary. */
  readonly inactiveCount: number;
  /** Columns that keep the approved value (`YearResultHeld`); then `rows` is empty: the entry is about a column, not about rows. */
  readonly held: readonly HeldColumnRef[];
  /** The columns in `held` have no result at all (`YearResultMissing`) instead of an approved one. */
  readonly missingYear: boolean;
  /** The columns in `held` were not compared with a new number: data of another month changed (`YearResultOutdated`). */
  readonly outdatedYear: boolean;
}

/**
 * Groups rows without a rule by table (and sheet) in the order of the document's sheets and tables.
 *
 * ⛔ The repeats "1 (S01), 2 (S02), 1 (S01)…" of the old banner are the SAME row keys of DIFFERENT tables merged into one
 * row without a table name. Here the group key is the table (code + sheet copy), and a row in the group is a unique `rowKey`.
 *
 * ⚠ A table problem whose table is not in the document's table list (the table is hidden or removed from the template) stays
 * in the list with the table code instead of the name and without a jump — hiding it would show a smaller count than there is.
 *
 * ✎ UAT 08.11 b3: the table hint (`hints`, from the same server response) — allowed values of the rule columns; an option
 * of one column is just the value, of several — "Column = value" joined by " · ", a column without a restriction is skipped.
 */
export function groupUnmatchedRows(
  issues: readonly CalculationIssue[],
  tables: readonly DocumentTableDto[],
  hints: readonly CalculationIssueTableHint[] = [],
): readonly UnmatchedTableGroup[] {
  const tableOf = new Map<string, DocumentTableDto>();
  for (const table of tables) tableOf.set(groupKey(table.tableCode, copyFieldsOf(table).sheetCopyId), table);
  const hintOf = new Map<string, CalculationIssueTableHint>();
  for (const hint of hints) hintOf.set(groupKey(hint.tableCode, hint.sheetCopyId ?? null), hint);

  const byKey = new Map<
    string,
    {
      table: DocumentTableDto | undefined;
      code: string;
      methodology: string | null;
      rejected: boolean;
      missingInputs: boolean;
      stepError: boolean;
      inactive: boolean;
      inactiveCount: number;
      held: Map<string, HeldColumnRef>;
      missingYear: boolean;
      outdatedYear: boolean;
      tableKey: string;
      rows: Map<string, UnmatchedRowRef>;
      traceOff: Map<number, TraceOffMethodology>;
    }
  >();
  for (const issue of issues) {
    const tableKey = groupKey(issue.tableCode, issue.sheetCopyId ?? null);
    // ✎ 10.11: rows rejected by the category rule — a separate group of the same table: the cause and action differ from "without a rule".
    // AN-164: rows without formula inputs — their own group with the same row shape (the rule and the columns that must be filled in).
    const missingInputs = issue.kind === MissingInputsKind;
    const rejected = missingInputs || issue.kind === CategoryRuleRejectedKind;
    // B66: step errors and the inactive summary — their own groups of the same table (the cause and action differ).
    const stepError = issue.kind === StepErrorKind;
    const inactive = issue.kind === RowInactiveKind;
    const missingYear = issue.kind === YearResultMissingKind;
    const outdatedYear = issue.kind === YearResultOutdatedKind;
    const held = issue.kind === YearResultHeldKind || missingYear || outdatedYear;
    const key = held
      ? `${tableKey}!year${missingYear ? 'Missing' : outdatedYear ? 'Outdated' : ''}`
      : inactive
      ? `${tableKey}!inactive`
      : stepError
        ? `${tableKey}!steps`
        : missingInputs
          ? `${tableKey}!inputs`
          : rejected
            ? `${tableKey}!rejected`
            : tableKey;
    let group = byKey.get(key);
    if (group === undefined) {
      group = {
        table: tableOf.get(tableKey),
        code: issue.tableCode,
        methodology: null,
        rejected,
        missingInputs,
        stepError,
        inactive,
        inactiveCount: 0,
        held: new Map(),
        missingYear,
        outdatedYear,
        tableKey,
        rows: new Map(),
        traceOff: new Map(),
      };
      byKey.set(key, group);
    }
    const trace = stepError ? traceStateOf(issue.traceSteps) : null;
    if (trace === 'NotRecorded' && issue.methodologyId !== null && issue.methodologyId !== undefined) {
      group.traceOff.set(issue.methodologyId, {
        methodologyId: issue.methodologyId,
        code: issue.methodologyCode ?? null,
      });
    }
    group.methodology ??= issue.methodologyCode ?? null;
    if (inactive) {
      // Table summary: the count from the server. A year (YearWithMonthColumns) has a summary per month for the SAME rows
      // of the yearly sheet: we take the largest (worst month), a sum would count the same row once per month.
      group.inactiveCount = Math.max(group.inactiveCount, issue.affectedCount ?? 1);
      continue;
    }
    if (held) {
      const column = issue.columns?.[0];
      const code = column?.code ?? issue.stepCode ?? '';
      group.held.set(code, {
        code,
        name: column === undefined ? code : collapseShortName(localized(column.nameL10n)) || code,
        rowKey: issue.rowKey,
        months: heldMonthsOf(issue.errorCode),
        earlierMethodology: heldFromEarlierMethodology(issue.errorCode),
      });
      continue;
    }
    if (!group.rows.has(issue.rowKey)) {
      group.rows.set(issue.rowKey, {
        rowKey: issue.rowKey,
        rowNumber: issue.rowNumber,
        currentValues: rejected ? null : (issue.currentValues ?? null),
        ruleCode: rejected ? (issue.ruleCode ?? null) : null,
        missingColumns: rejected ? missingColumnsOf(issue.columns) : [],
        stepError: stepError
          ? {
              step: issue.stepCode ?? '?',
              error: issue.errorCode ?? '?',
              failedSteps: Math.max(1, issue.affectedCount ?? 1),
              trace,
              methodologyId: issue.methodologyId ?? null,
              monthNumber: issue.monthNumber ?? null,
            }
          : null,
      });
    }
  }

  const order = (table: DocumentTableDto | undefined): readonly [number, number, number] =>
    table === undefined
      ? [Number.MAX_SAFE_INTEGER, Number.MAX_SAFE_INTEGER, Number.MAX_SAFE_INTEGER]
      : [table.sheetOrdinal, table.copyOrdinal, table.tableOrdinal];

  return [...byKey.entries()]
    .sort(([keyA, a], [keyB, b]) => {
      const [sa, ca, ta] = order(a.table);
      const [sb, cb, tb] = order(b.table);

      return sa - sb || ca - cb || ta - tb || keyA.localeCompare(keyB);
    })
    .map(([key, group]) => {
      const hint = group.rejected || group.stepError || group.inactive || group.held.size > 0 ? undefined : hintOf.get(group.tableKey);

      return {
        key,
        sheetName: group.table === undefined ? '' : sheetNameOf(group.table),
        tableName: group.table === undefined ? group.code : localized(group.table.tableNameL10n) || group.code,
        tableInstanceId: group.table?.tableInstanceId ?? null,
        methodologyCode: group.methodology,
        hint: hint === undefined ? null : hintTextOf(hint),
        rows: [...group.rows.values()]
          .map((row) => (hint === undefined ? { ...row, currentValues: null } : row))
          .sort((a, b) => a.rowNumber - b.rowNumber),
        rejected: group.rejected,
        missingInputs: group.missingInputs,
        stepError: group.stepError,
        traceOff: [...group.traceOff.values()].sort((a, b) => a.methodologyId - b.methodologyId),
        inactive: group.inactive,
        inactiveCount: group.inactiveCount,
        held: [...group.held.values()],
        missingYear: group.missingYear,
        outdatedYear: group.outdatedYear,
      };
    });
}

/** How many rows in the group: individual rows, and for the inactive summary (B66) — its count. */
export function groupRowCount(group: UnmatchedTableGroup): number {
  return group.inactive ? group.inactiveCount : group.rows.length;
}

/** Total number of rows in the groups. */
export function unmatchedRowCount(groups: readonly UnmatchedTableGroup[]): number {
  return groups.reduce((sum, group) => sum + groupRowCount(group), 0);
}

function hintTextOf(hint: CalculationIssueTableHint): UnmatchedTableHint {
  const columns = hint.columns.map((column) => localized(column.nameL10n) || column.code);
  const single = columns.length === 1;
  const options = hint.options
    .map((option) =>
      single
        ? (option[0] ?? '')
        : option
            // ✎ fg6 F13 P3: column names — once in "Calculated only for "A, B"", the option — values joined by " / ";
            // a column the rule does not restrict — "any".
            .map((value) => (value === '' ? t('document.unmatchedRows.anyValue') : value))
            .join(' / '),
    )
    .filter((text) => text.length > 0);

  const methodologies = hint.methodologies.map((m) => localized(m.nameL10n ?? null) || m.code);

  return { columns, options: [...new Set(options)], methodologies, unrecognizedCondition: hint.unrecognizedCondition ?? null, optionsPart: hint.optionsPart ?? null };
}

function groupKey(tableCode: string, sheetCopyId: number | null): string {
  return sheetCopyId === null ? tableCode : `${tableCode}#${String(sheetCopyId)}`;
}

function sheetNameOf(table: DocumentTableDto): string {
  const copy = copyFieldsOf(table);
  const own = copy.sheetCopyId === null ? '' : localized(copy.displayNameL10n ?? null);

  return own.length > 0 ? own : localized(table.sheetNameL10n) || table.sheetCode;
}

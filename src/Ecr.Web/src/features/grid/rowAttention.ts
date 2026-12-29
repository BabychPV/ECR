import type { TableSliceDto } from '@/api/types';
import type { DocumentPeriod } from '@/features/documents/documentPeriod';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { t } from '@/shared/i18n';
import { cellKey } from './permissions';
import { rowIndexOf } from './rowIndex';
import { rowKeyText } from './rowKeyText';
import type { LockedRowItem, PeriodRowFindings, RowAttentionItem, TableAttention } from './rowAttentionStore';

export {
  publishTableAttention,
  requestAttentionFocus,
  useRowFindings,
  type LockedRowItem,
  type RowAttentionItem,
  type TableAttention,
} from './rowAttentionStore';

/**
 * ✎ UAT 08.11 (Water Report, row "Sea Water Intake"; the person: "why is the row red and with exclamation marks in
 * the corner?", "we need to check the issues list, it seems not to work to me").
 *
 * A red row with a "!" sign in the corner of each cell is the `orphaned` state (`cell-states.css`): the nightly
 * reference check (`OrphanScanPlan`) marked the row because its registry value (here — "Permit number") is not valid
 * in this period. The grid showed ONLY the colour and the sign: no hint in the cell, no word next to the row label, and no
 * item in Issues (Issues are the results of rule checks, and this mark is not one of them). The row's months are closed
 * (`PeriodClosed`), and for that reason too the operator could not change anything — this was not stated anywhere either.
 *
 * Here — the reason IN WORDS for the row (next to the label) and the table state for the shared store
 * (`rowAttentionStore.ts`), from which Issues and the save-status line read it.
 */

/**
 * List of column names: every run of three or more consecutive columns in the slice is given as a range
 * ("January–August"), the rest — comma-separated. The order is the slice's column order.
 */
export function describeColumns(slice: TableSliceDto, codes: ReadonlySet<string>): string | null {
  const indices = slice.columns.flatMap((column, index) => (codes.has(column.code) ? [index] : []));
  if (indices.length === 0) return null;

  const nameAt = (index: number): string => slice.columns[index]?.header || slice.columns[index]?.code || '';
  const runs: number[][] = [];
  for (const index of indices) {
    const last = runs[runs.length - 1];
    if (last !== undefined && last[last.length - 1] === index - 1) last.push(index);
    else runs.push([index]);
  }

  return runs
    .map((run) =>
      run.length > 2 ? `${nameAt(run[0] ?? 0)}–${nameAt(run[run.length - 1] ?? 0)}` : run.map(nameAt).join(', '),
    )
    .join(', ');
}

/**
 * Slice columns in which the server rejected at least one cell (of row `rowKey`, if given) because of a closed period.
 *
 * ⛔ fx-table-filter-freeze-counts: for one row NO other row is visited. `lockedRowsOf` calls it for every row, and a search of
 * the row here cost 6,430 × 6,430 comparisons - a second of a frozen page (guard: `rowAttention.linear.test.ts`).
 */
export function lockedColumnsOf(slice: TableSliceDto, rowKey?: string): Set<string> {
  const codes = new Set<string>();
  if (!hasClosedCells(slice)) return codes;
  const keys = rowKey === undefined ? slice.rows.map((row) => row.rowKey) : [rowKey];
  for (const column of slice.columns) {
    if (keys.some((key) => slice.cellPermissions[cellKey(key, column.code)] === 'PeriodClosed')) codes.add(column.code);
  }

  return codes;
}

const closedCells = new WeakMap<TableSliceDto['cellPermissions'], boolean>();

/** Whether the slice has a cell of a closed period at all; remembered by the permissions object (a slice is never edited in place). */
function hasClosedCells(slice: TableSliceDto): boolean {
  const permissions = slice.cellPermissions;
  let found = closedCells.get(permissions);
  if (found === undefined) {
    found = false;
    for (const key in permissions) {
      if (permissions[key] === 'PeriodClosed') {
        found = true;
        break;
      }
    }
    closedCells.set(permissions, found);
  }

  return found;
}

/** Month of a `MonthsInColumns` table column (D-441): number 1..12 and the period it corresponds to. */
export interface ColumnMonth {
  readonly monthNumber: number;
  readonly periodKey: number;
}

const NoColumnMonths: ReadonlyMap<string, ColumnMonth> = new Map();

/** Registry entry name by registry and id; `undefined` — unknown (the list has not arrived yet). */
export type LookupLabelOf = (registryId: number, id: number) => string | undefined;

/**
 * ✎ B51 (3): columns that describe a dynamic table row, in priority order: description ("Description of equipment"),
 * then type ("Type of equipment"). Headers are in the reader's language, hence ru/kz too. A dynamic row has no template label.
 */
const DescriptiveHeaders: readonly RegExp[] = [/descr|опис|сипаттама/i, /\btype\b|(^|\s)тип|түр/i];

/** Cell text for a name: a string — as is; a registry — the entry name; anything else (numbers, dates, ids without a name) — no. */
function cellName(column: TableSliceDto['columns'][number], raw: unknown, lookupLabel: LookupLabelOf | undefined): string {
  if (column.dataType === 'String') return typeof raw === 'string' ? raw.trim() : '';
  if (column.dataType !== 'Lookup' || column.lookupRegistryDefId === null || lookupLabel === undefined) return '';
  const id = typeof raw === 'number' ? raw : typeof raw === 'string' && raw.trim() !== '' ? Number(raw) : Number.NaN;

  return Number.isInteger(id) ? (lookupLabel(column.lookupRegistryDefId, id)?.trim() ?? '') : '';
}

/**
 * Row name for an Issues item: the template label; if none — the first non-empty descriptive column (description, then type);
 * if none either — `null` (the sentence keeps the row code).
 */
function rowNameOf(slice: TableSliceDto, row: TableSliceDto['rows'][number], lookupLabel: LookupLabelOf | undefined): string | null {
  const label = row.label?.trim() ?? '';
  if (label !== '' && label !== row.rowKey) return label;

  for (const pattern of DescriptiveHeaders) {
    for (const column of slice.columns) {
      if (!pattern.test(column.header || column.code)) continue;
      const name = cellName(column, row.cells[column.code], lookupLabel);
      if (name !== '' && name !== row.rowKey) return name;
    }
  }

  return null;
}

/** Numbers of the months in a period that is not a month; empty - its days are not known. */
function monthsOfPeriod(period: DocumentPeriod): number[] {
  if (period.start === null || period.end === null) return [];
  const indexOf = (day: string): number => Number(day.slice(0, 4)) * 12 + Number(day.slice(5, 7)) - 1;
  const first = indexOf(period.start);
  const count = Math.min(12, Math.max(0, indexOf(period.end) - first + 1));

  return Array.from({ length: count }, (_, i) => ((first + i) % 12) + 1);
}

/**
 * ✎ 12.11 (the person, doc 96 October 2026, T3_00): closed months — PER ROW, by row name and month names, not
 * one sentence per table with raw column headers ("Running hours per month (hour)–Gas consumption (Sm3),
 * January. RH during exceeding–…"). The column's month — from `monthOf` (state of the sheet's month columns, already on the client);
 * a non-month column — the slice's own month, or the months of `period` when the slice is not of a month. Rows without closed cells are not an item.
 */
export function lockedRowsOf(
  slice: TableSliceDto,
  monthOf: ReadonlyMap<string, ColumnMonth> = NoColumnMonths,
  lookupLabel?: LookupLabelOf,
  period: DocumentPeriod | null = null,
): LockedRowItem[] {
  const own = period === null ? [slice.periodKey % 100] : monthsOfPeriod(period);
  const items: LockedRowItem[] = [];
  if (!hasClosedCells(slice)) return items;
  // ⛔ Paging: this runs on every page that lands - per row its OWN cells only (a per-row scan of the whole table was rows²,
  // seconds of main thread on a 5 000-row table, `rowAttention.lockedRowsScale.test.ts`).
  for (const [index, row] of slice.rows.entries()) {
    const codes = lockedColumnsOf(slice, row.rowKey);
    if (codes.size === 0) continue;
    const first = slice.columns.find((column) => codes.has(column.code));
    const months = new Map<number, readonly number[]>();
    for (const code of codes) {
      const month = monthOf.get(code);
      const numbers = month === undefined ? own : [month.monthNumber];
      if (numbers.every((number) => number >= 1 && number <= 12)) months.set(month?.periodKey ?? slice.periodKey, numbers);
    }
    const periodKeys = [...months.keys()].sort((a, b) => a - b);
    items.push({
      key: `${String(slice.tableInstanceId)}:${row.rowKey}:locked`,
      tableInstanceId: slice.tableInstanceId,
      periodKey: slice.periodKey,
      rowKey: row.rowKey,
      rowName: rowNameOf(slice, row, lookupLabel),
      rowOrdinal: index + 1,
      months: [...new Set(periodKeys.flatMap((key) => months.get(key) ?? []))],
      periodKeys,
      columns: describeColumns(slice, codes) ?? '',
      columnCode: first?.code ?? '',
    });
  }

  return items;
}

/**
 * ✎ UAT 08.11 (F13-p209 P2-2): WHICH registry value of the row is invalid and why — the entry name and its validity
 * ("KZ55TST00000055, valid 01.03.2026 – …"), not just "value is invalid". The wording is as in rule (h)
 * (`err.ECR-CELL-4223.permitNotCoveringMonths`: «permit {permit} is valid {validity} and does not cover …»).
 */
export interface RowLookupProblem {
  /** Column is a "Permits" target (permit type header or group): text about the permit. */
  readonly permit: boolean;
  /** Column name (for non-permits). */
  readonly column: string;
  /** Entry name. */
  readonly value: string;
  /** Validity `dd.MM.yyyy – dd.MM.yyyy` (`…` — no bound). */
  readonly validity: string;
  /** `PeriodKind` when the period is not a month: the text names a quarter, not a month. */
  readonly periodKind?: string;
}

/** What is known about a registry entry: name and validity (`validTo` — exclusive bound, as on the server). */
export interface LookupEntryValidity {
  readonly label: string;
  readonly validFrom: string | null;
  readonly validTo: string | null;
}

function ddmmyyyy(iso: string): string {
  const [year, month, day] = iso.slice(0, 10).split('-');

  return `${day ?? ''}.${month ?? ''}.${year ?? ''}`;
}

/** Validity the same as the server's `PermitMonthCoverage.DescribeValidity`: `validTo` is exclusive, so the display is the day before it. */
export function describeValidity(validFrom: string | null, validTo: string | null): string {
  const from = validFrom === null ? '…' : ddmmyyyy(validFrom);
  let to = '…';
  if (validTo !== null) {
    const date = new Date(`${validTo.slice(0, 10)}T00:00:00Z`);
    date.setUTCDate(date.getUTCDate() - 1);
    to = ddmmyyyy(date.toISOString());
  }

  return `${from} – ${to}`;
}

/**
 * Whether the entry is valid on at least one day of month `periodKey` (`YYYYMM`), or of `period` when it is not a month. Days that are not known: `true`,
 * nothing is said about the entry.
 */
export function coversPeriod(
  entry: Pick<LookupEntryValidity, 'validFrom' | 'validTo'>,
  periodKey: number,
  period: DocumentPeriod | null = null,
): boolean {
  if (period !== null) return period.start === null || period.end === null || overlaps(entry, period.start, period.end);
  const year = Math.floor(periodKey / 100);
  const month = periodKey % 100;
  const mm = String(month).padStart(2, '0');
  const first = `${String(year)}-${mm}-01`;
  const last = `${String(year)}-${mm}-${String(new Date(Date.UTC(year, month, 0)).getUTCDate()).padStart(2, '0')}`;

  return overlaps(entry, first, last);
}

function overlaps(entry: Pick<LookupEntryValidity, 'validFrom' | 'validTo'>, first: string, last: string): boolean {
  const from = entry.validFrom?.slice(0, 10) ?? null;
  const to = entry.validTo?.slice(0, 10) ?? null;

  return (from === null || from <= last) && (to === null || to > first);
}

/**
 * For each row with a lost reference — the first registry value whose validity does not cover the slice period.
 * `entryOf` gives the entry by registry and id (list as of a date or a fetched closed one); an unknown entry is skipped
 * (then the general text remains).
 */
export function rowLookupProblemsOf(
  slice: TableSliceDto,
  entryOf: (registryId: number, id: number) => LookupEntryValidity | undefined,
  isPermitRegistry: (registryId: number) => boolean,
  period: DocumentPeriod | null = null,
): ReadonlyMap<string, RowLookupProblem> {
  const problems = new Map<string, RowLookupProblem>();
  const lookups = slice.columns.filter((column) => column.dataType === 'Lookup' && column.lookupRegistryDefId !== null);
  if (lookups.length === 0) return problems;

  for (const row of slice.rows) {
    if (row.isOrphaned !== true) continue;
    for (const column of lookups) {
      const raw: unknown = row.cells[column.code];
      const id = typeof raw === 'number' ? raw : typeof raw === 'string' && raw.trim() !== '' ? Number(raw) : Number.NaN;
      const registryId = column.lookupRegistryDefId;
      if (!Number.isInteger(id) || registryId === null) continue;
      const entry = entryOf(registryId, id);
      if (entry === undefined || coversPeriod(entry, slice.periodKey, period)) continue;

      problems.set(row.rowKey, {
        permit: isPermitRegistry(registryId),
        column: column.header || column.code,
        value: entry.label,
        validity: describeValidity(entry.validFrom, entry.validTo),
        ...(period === null ? {} : { periodKind: period.kind }),
      });
      break;
    }
  }

  return problems;
}

function problemText(problem: RowLookupProblem, periodKey: number): string {
  const period = formatPeriodKey(periodKey, problem.periodKind) || String(periodKey);

  return problem.permit
    ? t('grid.rowAttention.permitNotCovering', { permit: problem.value, validity: problem.validity, period })
    : t('grid.rowAttention.valueNotCovering', {
        value: problem.value,
        column: problem.column,
        validity: problem.validity,
        period,
      });
}

/**
 * Reason for the row in words; `null` — the row needs no attention. Order of actions: first — what to fix (a permit
 * valid in the period), then — that the month is closed and must be reopened.
 */
export function rowAttentionReason(slice: TableSliceDto, rowKey: string, problem?: RowLookupProblem): string | null {
  const row = rowIndexOf(slice).get(rowKey);
  if (row?.isOrphaned !== true) return null;

  const locked = describeColumns(slice, lockedColumnsOf(slice, rowKey));
  const orphaned = problem === undefined ? t('grid.rowAttention.orphaned') : problemText(problem, slice.periodKey);

  return locked === null ? orphaned : `${orphaned} ${t('grid.rowAttention.locked', { months: locked })}`;
}

/**
 * ✎ F13-p210: check warning on the row — rule (h) `PERMIT-VALIDITY`, level `Warning` (the permit does not
 * cover months with only computed values). Taken from the check result that Issues already reads: only
 * findings of this period, this table and in the permit cell (the slice's registry column); the text is the server's, in the
 * reader's language. Several findings of a row — separated by a space. Empty — the row has no warning.
 */
export function rowWarningsOf(
  slice: TableSliceDto,
  tableDefId: number,
  findings: PeriodRowFindings | null,
): ReadonlyMap<string, string> {
  const warnings = new Map<string, string>();
  if (findings === null || findings.periodKey !== slice.periodKey) return warnings;

  const lookupColumns = new Set(slice.columns.filter((column) => column.dataType === 'Lookup').map((column) => column.code));
  const rowKeys = new Set(slice.rows.map((row) => row.rowKey));
  for (const finding of findings.findings) {
    if (finding.tableDefId !== tableDefId || !rowKeys.has(finding.rowKey)) continue;
    if (finding.columnCode === null || !lookupColumns.has(finding.columnCode)) continue;
    const before = warnings.get(finding.rowKey);
    if (before?.includes(finding.message) === true) continue;
    warnings.set(finding.rowKey, before === undefined ? finding.message : `${before} ${finding.message}`);
  }

  return warnings;
}

/** Where the warning "!" leads: the first check item of this row in Issues. */
export function rowWarningFocusKey(tableDefId: number, rowKey: string): string {
  return `finding:${String(tableDefId)}:${rowKey}`;
}

const NoProblems: ReadonlyMap<string, RowLookupProblem> = new Map();
const NoWarnings: ReadonlyMap<string, string> = new Map();
const bySlice = new WeakMap<
  TableSliceDto,
  {
    problems: ReadonlyMap<string, RowLookupProblem>;
    warnings: ReadonlyMap<string, string>;
    tableDefId: number | undefined;
    monthOf: ReadonlyMap<string, ColumnMonth>;
    lookupLabel: LookupLabelOf | undefined;
    period: DocumentPeriod | null;
    value: TableAttention;
  }
>();

/**
 * Table state for the store; remembered by slice object, the issue list and warnings (the same — the same
 * state). A row with a lost reference is an error (its warning, if any, is appended to the reason);
 * a row with only a warning — an item with `severity: 'Warning'` that leads to the check finding.
 */
export function tableAttentionOf(
  slice: TableSliceDto,
  problems: ReadonlyMap<string, RowLookupProblem> = NoProblems,
  warnings: ReadonlyMap<string, string> = NoWarnings,
  tableDefId?: number,
  monthOf: ReadonlyMap<string, ColumnMonth> = NoColumnMonths,
  lookupLabel?: LookupLabelOf,
  period: DocumentPeriod | null = null,
): TableAttention {
  const cached = bySlice.get(slice);
  if (
    cached?.problems === problems &&
    cached.warnings === warnings &&
    cached.tableDefId === tableDefId &&
    cached.monthOf === monthOf &&
    cached.lookupLabel === lookupLabel &&
    cached.period === period
  ) {
    return cached.value;
  }

  const rows: RowAttentionItem[] = [];
  for (const [index, row] of slice.rows.entries()) {
    const warning = warnings.get(row.rowKey);
    const reason = row.isOrphaned === true ? rowAttentionReason(slice, row.rowKey, problems.get(row.rowKey)) : null;
    if (reason === null && warning === undefined) continue;
    const base = {
      key: `${String(slice.tableInstanceId)}:${row.rowKey}`,
      tableInstanceId: slice.tableInstanceId,
      periodKey: slice.periodKey,
      rowKey: row.rowKey,
      rowLabel: row.label ?? rowKeyText(row.rowKey, index + 1),
      rowOrdinal: index + 1,
    };
    if (reason !== null) {
      rows.push({ ...base, reason: warning === undefined ? reason : `${reason} ${warning}` });
    } else if (warning !== undefined) {
      rows.push({
        ...base,
        reason: warning,
        severity: 'Warning',
        ...(tableDefId === undefined ? {} : { focusKey: rowWarningFocusKey(tableDefId, row.rowKey) }),
      });
    }
  }

  const value: TableAttention = {
    tableInstanceId: slice.tableInstanceId,
    ...(tableDefId === undefined ? {} : { tableDefId }),
    periodKey: slice.periodKey,
    rows,
    lockedMonths: describeColumns(slice, lockedColumnsOf(slice)),
    lockedRows: lockedRowsOf(slice, monthOf, lookupLabel, period),
  };
  bySlice.set(slice, { problems, warnings, tableDefId, monthOf, lookupLabel, period, value });

  return value;
}

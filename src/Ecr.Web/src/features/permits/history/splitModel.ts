import { EcrApiError } from '@/api/client';
import type { components } from '@/api/schema';
import { formatMonthYear } from '@/shared/format/period';
import type { DocumentPermitHistory, RowPermitHistory } from './api';

/**
 * Feature (j) P3, human 08.11 / mockup approved 09.11: pure helpers of the row case — which cells of a table are a
 * month shared by two permits, the history line of the permit cell, the parts' total, the refusals j3/j4.
 *
 * ⛔ No pro-rata anywhere: ECR never divides a value by days; the user types every part, the total is A + B.
 */
export type SplitMonth = components['schemas']['SplitMonthDto'];
export type SplitCellValue = components['schemas']['CellSplitValueDto'];
export type PermitHistoryItem = components['schemas']['PermitHistoryItemDto'];

/** One month cell of a row that the month splits between permits. */
export interface SplitCellMark {
  readonly rowKey: string;
  readonly columnCode: string;
  readonly month: SplitMonth;
  /** The stored value and the parts; `null` — the server listed the cell only in `columnCodes`. */
  readonly cell: SplitCellValue | null;
  /** Still needs a split: entered data and not every part filled. */
  readonly needsSplit: boolean;
  readonly isSplit: boolean;
  /** F200: the number is calculated: it may be divided, never must; its parts have to give it exactly. */
  readonly isCalculated: boolean;
  /** F200: parts of an earlier calculated number: the report does not use them until the number is divided again. */
  readonly outOfDate: boolean;
}

/**
 * A month cell that holds a value the server does NOT ask to split (a calculated cell, e.g. a Group row's formula — F13
 * p220 j7): never split, credited to the permit valid on the month's last day.
 */
export interface CreditedCellMark {
  readonly month: string;
  readonly permit: string;
  readonly lastDay: string;
}

/** What the grid of one table instance needs: split cells by `rowKey:columnCode`, rows with history by `rowKey`. */
export interface PermitGridMarks {
  readonly cells: ReadonlyMap<string, SplitCellMark>;
  readonly rows: ReadonlyMap<string, RowPermitHistory>;
  /** Calculated month cells of rows with history (no split marks, only «credited to …»). */
  readonly credited: ReadonlyMap<string, CreditedCellMark>;
  /** F200: the same cells as something to divide - for the dialog and the Inspector. */
  readonly calculated: ReadonlyMap<string, SplitCellMark>;
  /** F200: a number of a methodology that cannot be divided - the text that says why and what to do. */
  readonly whole: ReadonlyMap<string, WholeNumberKey>;
}

export type WholeNumberKey = 'permits.history.calculatedNotSplit' | 'permits.history.placeUnknown';

export const NoPermitMarks: PermitGridMarks = { cells: new Map(), rows: new Map(), credited: new Map(), calculated: new Map(), whole: new Map() };

export function cellKey(rowKey: string, columnCode: string): string {
  return `${rowKey}:${columnCode}`;
}

/** Rows of ONE table instance (table + sheet copy) with permit history. */
export function rowsOfTable(
  history: DocumentPermitHistory | undefined,
  tableDefId: number,
  sheetCopyId: number | null,
): readonly RowPermitHistory[] {
  return (history?.rows ?? []).filter((row) => row.tableDefId === tableDefId && (row.sheetCopyId ?? null) === sheetCopyId);
}

/** Split cells and history rows of one table instance (`NoPermitMarks` when there is nothing). */
export function permitGridMarksOf(
  history: DocumentPermitHistory | undefined,
  tableDefId: number,
  sheetCopyId: number | null,
): PermitGridMarks {
  const rows = rowsOfTable(history, tableDefId, sheetCopyId);
  if (rows.length === 0) return NoPermitMarks;

  const cells = new Map<string, SplitCellMark>();
  const credited = new Map<string, CreditedCellMark>();
  const calculated = new Map<string, SplitCellMark>();
  const whole = new Map<string, WholeNumberKey>();
  for (const row of rows) {
    for (const month of row.splitMonths) {
      const codes = new Set([...month.cells.map((cell) => cell.columnCode), ...month.columnCodes]);
      for (const columnCode of codes) {
        const cell = month.cells.find((candidate) => candidate.columnCode === columnCode) ?? null;
        const isSplit = cell?.isSplit === true;
        // ⛔ F13 p220 j7: «needs a split» is the SERVER's list only. A value it does not list, with no part entered, is
        // a calculated cell (never split) — it was marked «Split needed» here and no editor could open on it.
        const needsSplit = !isSplit && month.columnCodes.includes(columnCode);
        const anyPart = (cell?.parts ?? []).some((part) => wireDecimal(part) !== null);
        const last = month.parts[month.parts.length - 1];
        const isCalculated = cell?.isCalculated === true;
        const mark = { rowKey: row.rowKey, columnCode, month, cell, needsSplit, isSplit, isCalculated, outOfDate: isCalculated && !isSplit && anyPart };
        // No number, or a zero: nothing to divide.
        const hasNumber = !isNothing(cell?.total);
        const wholeBecause = cell?.wholeBecause ?? null;
        if (wholeBecause !== null && !anyPart) {
          if (hasNumber) whole.set(cellKey(row.rowKey, columnCode), wholeBecause === 'placeUnknown' ? 'permits.history.placeUnknown' : 'permits.history.calculatedNotSplit');
          continue;
        }
        if (isCalculated && hasNumber && !anyPart) calculated.set(cellKey(row.rowKey, columnCode), mark);
        if (!isSplit && !needsSplit && !anyPart && cell !== null && wireDecimal(cell.total) !== null && last !== undefined) {
          credited.set(cellKey(row.rowKey, columnCode), { month: month.month, permit: last.permit, lastDay: last.dayTo });
          continue;
        }
        cells.set(cellKey(row.rowKey, columnCode), mark);
      }
    }
  }

  return { cells, rows: new Map(rows.map((row) => [row.rowKey, row])), credited, calculated, whole };
}

/** `yyyy-MM-dd` → `dd.MM`; anything else as is. */
export function dayMonth(date: string): string {
  const match = /^(\d{4})-(\d{2})-(\d{2})/.exec(date);

  return match === null ? date : `${match[3] ?? ''}.${match[2] ?? ''}`;
}

/** `yyyy-MM-dd` → `dd.MM.yyyy`; anything else as is. */
export function dottedDate(date: string): string {
  const match = /^(\d{4})-(\d{2})-(\d{2})/.exec(date);

  return match === null ? date : `${match[3] ?? ''}.${match[2] ?? ''}.${match[1] ?? ''}`;
}

/** `dd.MM.yyyy` (server params) → `yyyy-MM-dd`; `null` — not that format. */
export function isoOfDotted(text: unknown): string | null {
  if (typeof text !== 'string') return null;
  const match = /^(\d{2})\.(\d{2})\.(\d{4})$/.exec(text.trim());

  return match === null ? null : `${match[3] ?? ''}-${match[2] ?? ''}-${match[1] ?? ''}`;
}

/** Days in a part, both ends included. */
export function dayCount(from: string, to: string): number {
  const start = Date.parse(`${from.slice(0, 10)}T00:00:00Z`);
  const end = Date.parse(`${to.slice(0, 10)}T00:00:00Z`);
  if (Number.isNaN(start) || Number.isNaN(end) || end < start) return 0;

  return Math.round((end - start) / 86_400_000) + 1;
}

/** `{ year, month }` of a `yyyy-MM-01` month. */
export function monthOf(month: string): { year: number; month: number } {
  return { year: Number(month.slice(0, 4)), month: Number(month.slice(5, 7)) };
}

/** ✎ C-10: label of the split unit — a month or "April 2026 – June 2026" for a quarter/year (`monthTo`). */
export function splitUnitLabel(month: Pick<SplitMonth, 'month' | 'monthTo'>): string {
  const from = monthOf(month.month);
  const fromLabel = formatMonthYear(from.year, from.month);
  if (month.monthTo === null || month.monthTo === undefined) return fromLabel;
  const to = monthOf(month.monthTo);

  return to.year === from.year && to.month === from.month ? fromLabel : `${fromLabel} – ${formatMonthYear(to.year, to.month)}`;
}

/**
 * A decimal from the wire (string or number) as canonical text; `null` — empty or not a number.
 *
 * ⚠ Decimals travel as strings (`e470777a`); `Number` is never applied to them here.
 */
export function wireDecimal(value: unknown): string | null {
  const text = typeof value === 'number' && Number.isFinite(value) ? String(value) : typeof value === 'string' ? value.trim() : '';

  return /^-?\d+(\.\d+)?$/.test(text) ? text : null;
}

function scaled(text: string, scale: number): bigint {
  const negative = text.startsWith('-');
  const [whole = '0', fraction = ''] = (negative ? text.slice(1) : text).split('.');
  const digits = BigInt(whole + fraction.padEnd(scale, '0'));

  return negative ? -digits : digits;
}

/** «3.0000000000000000» → «3», «1.50» → «1.5» (the server's decimal(28,16) shown like the grid; F13 p220). */
export function shortDecimal(text: string | null): string | null {
  if (text === null || !text.includes('.')) return text;

  return text.replace(/0+$/, '').replace(/\.$/, '');
}

/** No number, or a zero: there is nothing to divide. */
export function isNothing(value: unknown): boolean {
  return (shortDecimal(wireDecimal(value)) ?? '0') === '0';
}

/** Exact sum of canonical decimals (no float): the month total = A + B. */
export function addDecimals(values: readonly string[]): string {
  const scale = Math.max(0, ...values.map((value) => value.split('.')[1]?.length ?? 0));
  const sum = values.reduce((acc, value) => acc + scaled(value, scale), 0n);
  const negative = sum < 0n;
  const digits = (negative ? -sum : sum).toString().padStart(scale + 1, '0');
  const whole = digits.slice(0, digits.length - scale);
  const fraction = scale === 0 ? '' : digits.slice(digits.length - scale).replace(/0+$/, '');

  return `${negative ? '-' : ''}${whole}${fraction.length > 0 ? `.${fraction}` : ''}`;
}

/** Total of the parts; `null` while a part is empty or not a number. */
export function totalOfParts(parts: readonly (string | null)[]): string | null {
  if (parts.length === 0 || parts.some((part) => part === null)) return null;

  return addDecimals(parts as string[]);
}

/** F200: what the parts leave of the calculated number; an empty part counts as nothing. `null` — there is no number. */
export function leftToDivide(number: string | null, parts: readonly (string | null)[]): string | null {
  if (number === null) return null;

  return addDecimals([number, ...parts.map((part) => (part === null ? '0' : part.startsWith('-') ? part.slice(1) : `-${part}`))]);
}

/** F200: whose the calculated number is while it is not divided: the permit of the last day. */
export function wholeTo(mark: SplitCellMark): { permit: string; date: string } {
  const last = mark.month.parts[mark.month.parts.length - 1];

  return { permit: last?.permit ?? '', date: last === undefined ? '' : dottedDate(last.dayTo) };
}

/** F200: the numbers of a text about parts of an earlier number, as the wire has them. */
export function divideNumbers(mark: SplitCellMark): { entered: string; number: string } {
  const entered = (mark.cell?.parts ?? []).map((part) => wireDecimal(part)).filter((part): part is string => part !== null);

  return { entered: addDecimals(entered), number: shortDecimal(wireDecimal(mark.cell?.total)) ?? '—' };
}

/**
 * Initial values of the split dialog: the entered parts; for a cell not split yet, part A gets the old single value
 * (default 3 of the mockup, «was X») and the other parts stay empty — the user moves part of it to B. A calculated number
 * starts empty: nobody has said yet whose it is.
 */
export function initialParts(mark: SplitCellMark): readonly (string | null)[] {
  const count = mark.month.parts.length;
  const entered = (mark.cell?.parts ?? []).map((part) => shortDecimal(wireDecimal(part)));
  if (entered.some((part) => part !== null)) {
    return Array.from({ length: count }, (_, index) => entered[index] ?? null);
  }

  const single = mark.isCalculated ? null : shortDecimal(wireDecimal(mark.cell?.total));

  return Array.from({ length: count }, (_, index) => (index === 0 ? single : null));
}

/** j4: `422 ECR-CELL-4223 permitGap` — days with no permit, and the start date that closes the gap. */
export interface PermitGapRefusal {
  readonly next: string;
  readonly days: string;
  /** `yyyy-MM-dd`; `null` — the server named none. */
  readonly suggestedFrom: string | null;
}

export function permitGapOf(error: unknown): PermitGapRefusal | null {
  if (!(error instanceof EcrApiError)) return null;
  const ext = error.problem.extensions2 ?? {};
  // F13 p220 re-check: `…permitGapNoMove` — no start date closes the gap (no «move» fix); row and header variants.
  const key = ext['messageKey'];
  if (typeof key !== 'string' || !/^err\.ECR-(CELL|HDR)-4223\.permitGap(NoMove)?$/.test(key)) return null;

  return {
    next: typeof ext['next'] === 'string' ? ext['next'] : '',
    days: typeof ext['days'] === 'string' ? ext['days'] : '',
    suggestedFrom: isoOfDotted(ext['suggestedFrom']),
  };
}

// Consumer: PM-07 (permit pages: row form, paste from Excel, wide table).
import { parseBlock, pastedBool } from '@/features/registries/rc812/rowModel';
import type { PermitCellValue, PermitColumn } from './columns';

/**
 * Paste a block from Excel into a permit table (PM-06). Mockup: dialog "Paste from Excel…"
 * (`screens-permits.js`, `ctx.dialog('paste-rows')`). One text line = one table row,
 * columns — in the order of {@link PasteColumn}. Splitting into rows/cells and "yes/no" — from
 * `features/registries/rc812/rowModel.ts` (`parseBlock`, `pastedBool`), not a copy.
 *
 * ⚠ The mockup used `parseFloat` (which accepts "12abc" as 12). Here a number is parsed strictly, and
 * an unrecognized one is not invented but becomes `null` with an entry in `issues` — the row is still added and
 * marked in the table, so the person fixes it there (the dialog hint text).
 */

/** Column for paste: array order = cell order. */
export type PasteColumn = Pick<PermitColumn, 'code' | 'type'>;

/** `limit` — more than {@link MaxPastedRows} pasted: extra rows discarded (not silently). */
export type PasteIssueReason = 'number' | 'bool' | 'date' | 'limit';

/** Row ceiling per paste: a larger block slows the browser, and one permit does not have that many rows. */
export const MaxPastedRows = 5000;

/**
 * Unrecognized cell: paste row number (from 1, without empty ones), column, and raw text.
 * For `limit`: `row` — the first discarded row (`MaxPastedRows + 1`), `column` and `text` are empty.
 */
export interface PasteIssue {
  readonly row: number;
  readonly column: string;
  readonly text: string;
  readonly reason: PasteIssueReason;
}

export interface PastedRow {
  readonly values: Readonly<Record<string, PermitCellValue>>;
}

export interface PasteResult {
  readonly rows: PastedRow[];
  readonly issues: PasteIssue[];
  /** Cells to the right of the last column (discarded). */
  readonly extraCells: number;
}

const SpaceLike = /[\s   ]/g;
const PlainNumber = /^[+-]?(?:\d+\.?\d*|\.\d+)(?:e[+-]?\d+)?$/i;

/** `1,234,567` / `1.234.567` → `1234567`; any other form with several separators — not a number. */
function thousandsOnly(text: string, separator: ',' | '.'): string {
  const escaped = separator === '.' ? '\\.' : ',';
  const grouped = new RegExp(`^[+-]?\\d{1,3}(?:${escaped}\\d{3})+$`);
  return grouped.test(text) ? text.split(separator).join('') : 'NaN';
}

/**
 * A number from Excel: spaces (including non-breaking) as thousands separator; the decimal separator — comma or
 * period. If both signs are present, the decimal is the LAST one, the other is thousands (`1.234,5` and `1,234.5` →
 * 1234.5). A single comma without a period — decimal (`1,234` → 1.234): the Russian-language Excel format.
 * `null` — not a number.
 */
export function parseLocaleNumber(text: string): number | null {
  const compact = text.replace(SpaceLike, '');
  if (compact === '') return null;

  const lastComma = compact.lastIndexOf(',');
  const lastDot = compact.lastIndexOf('.');
  let normalized: string;

  if (lastComma >= 0 && lastDot >= 0) {
    const decimal = lastComma > lastDot ? ',' : '.';
    const thousands = decimal === ',' ? /\./g : /,/g;
    normalized = compact.replace(thousands, '').replace(decimal, '.');
  } else if (lastComma >= 0) {
    // Several commas — only thousands groups (`1,234,567`); one comma — decimal.
    normalized = compact.split(',').length > 2 ? thousandsOnly(compact, ',') : compact.replace(',', '.');
  } else {
    normalized = compact.split('.').length > 2 ? thousandsOnly(compact, '.') : compact;
  }

  if (!PlainNumber.test(normalized)) return null;
  const value = Number(normalized);
  return Number.isFinite(value) ? value : null;
}

/** Date: ISO `YYYY-MM-DD` or `D.M.YYYY` (Excel format); a real calendar one. Anything else — `null`. */
export function parseLocaleDate(text: string): string | null {
  const value = text.trim();
  let year: number;
  let month: number;
  let day: number;

  const iso = /^(\d{4})-(\d{1,2})-(\d{1,2})$/.exec(value);
  const dotted = /^(\d{1,2})\.(\d{1,2})\.(\d{4})$/.exec(value);
  if (iso !== null) {
    year = Number(iso[1]);
    month = Number(iso[2]);
    day = Number(iso[3]);
  } else if (dotted !== null) {
    day = Number(dotted[1]);
    month = Number(dotted[2]);
    year = Number(dotted[3]);
  } else {
    return null;
  }

  const probe = new Date(Date.UTC(year, month - 1, day));
  const real =
    probe.getUTCFullYear() === year && probe.getUTCMonth() === month - 1 && probe.getUTCDate() === day;
  if (!real) return null;

  return `${String(year).padStart(4, '0')}-${String(month).padStart(2, '0')}-${String(day).padStart(2, '0')}`;
}

function convert(
  column: PasteColumn,
  raw: string,
): { value: PermitCellValue; reason: PasteIssueReason | null } {
  const text = raw.trim();
  if (text === '') return { value: null, reason: null };

  switch (column.type) {
    case 'number': {
      const value = parseLocaleNumber(text);
      return value === null ? { value: null, reason: 'number' } : { value, reason: null };
    }
    case 'bool': {
      const value = pastedBool(text);
      return value === null ? { value: null, reason: 'bool' } : { value: value === 'true', reason: null };
    }
    case 'date': {
      const value = parseLocaleDate(text);
      return value === null ? { value: null, reason: 'date' } : { value, reason: null };
    }
    default:
      return { value: text, reason: null };
  }
}

/** Parses the pasted block into rows by the ordered columns. Empty rows are skipped. */
export function parsePastedRows(text: string, columns: readonly PasteColumn[]): PasteResult {
  return parsePastedLines(parseBlock(text), columns);
}

/** The same for already split rows (cells in `columns` order, e.g. after matching the file columns). */
export function parsePastedLines(lines: readonly (readonly string[])[], columns: readonly PasteColumn[]): PasteResult {
  const rows: PastedRow[] = [];
  const issues: PasteIssue[] = [];
  let extraCells = 0;

  for (const line of lines) {
    if (line.every((cell) => cell.trim() === '')) continue;

    if (rows.length >= MaxPastedRows) {
      // One record about exceeding, not one per each extra row; the rest is not parsed.
      issues.push({ row: MaxPastedRows + 1, column: '', text: '', reason: 'limit' });
      break;
    }

    const rowNumber = rows.length + 1;
    const values: Record<string, PermitCellValue> = {};

    columns.forEach((column, index) => {
      const raw = line[index] ?? '';
      const { value, reason } = convert(column, raw);
      values[column.code] = value;
      if (reason !== null) issues.push({ row: rowNumber, column: column.code, text: raw.trim(), reason });
    });

    extraCells += Math.max(0, line.length - columns.length);
    rows.push({ values });
  }

  return { rows, issues, extraCells };
}

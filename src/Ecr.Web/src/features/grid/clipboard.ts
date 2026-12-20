/**
 * Exchange with the Excel clipboard (criterion FQ-1 #3 and #4).
 *
 * ⚠ The most common reason a grid library is unsuitable. Therefore parsing and
 * assembly are extracted into **pure functions**: they can be verified without the DOM, without
 * the library and without the server, and they determine whether numbers land in the
 * right cells.
 */

import { formatLocale } from '@/shared/format';
import { t } from '@/shared/i18n';
import type { ClipboardMatrix } from './tsvClipboard';

/**
 * How the clipboard text was read as a number.
 *
 * - `number`: an unambiguous number; `text`: an invariant notation (dot as
 *   decimal separator, no digit grouping; exponent, if present, preserved).
 * - `ambiguous`: the string reads as a number in TWO ways, and the interface
 *   locale does not resolve the ambiguity (`1,234` in `en`). Guessing is not allowed.
 * - `text`: not a number at all.
 */
type NumberReading =
  | { kind: 'number'; text: string }
  | { kind: 'ambiguous'; asGroup: string; asDecimal: string }
  | { kind: 'text' };

/** Locale separators: grouping and decimal. */
interface Separators {
  group: string;
  decimal: string;
}

/**
 * Memoization of separators per locale: `readNumber` is called for every clipboard
 * cell (500×60 in ФВ-14.4), and `formatToParts` reads ICU data each time.
 */
const separatorsByLocale = new Map<string, Separators>();

/**
 * Locale separators come from the same `Intl.NumberFormat` the grid uses to SHOW
 * numbers (`formatDecimal` -> `formatLocale()`). One source of truth: what the grid
 * writes, paste reads.
 */
function separatorsOf(locale: string): Separators {
  const hit = separatorsByLocale.get(locale);
  if (hit !== undefined) return hit;

  const parts = new Intl.NumberFormat(locale, { useGrouping: true }).formatToParts(1234567.5);
  const made: Separators = {
    group: parts.find((part) => part.type === 'group')?.value ?? '',
    decimal: parts.find((part) => part.type === 'decimal')?.value ?? '.',
  };

  separatorsByLocale.set(locale, made);

  return made;
}

/** Whether the string is a valid integer with `separator` digit grouping (`1,234,567`). */
function isGrouped(text: string, separator: string): boolean {
  const [head, ...rest] = text.split(separator);

  return (
    head !== undefined &&
    /^\d{1,3}$/.test(head) &&
    rest.length > 0 &&
    rest.every((group) => /^\d{3}$/.test(group))
  );
}

/**
 * Reads clipboard text as a number using the separators of the CURRENT interface locale.
 *
 * ⛔ Until 2026-09-28 a "single comma" was always considered decimal. But the English
 * interface itself shows `4,242` (comma = grouping), and the value `1,234` from en-US Excel
 * landed in `Decimal` as `1.234`, a thousand times smaller, and the server
 * accepted it. Now the rules are as follows (spaces, including non-breaking ones, are always grouping
 * and are discarded):
 *
 * 1. Both dot and comma present: the decimal one is the one that comes LAST and only once;
 *    the other must be valid grouping (`1,234.5`, `1.234,5`).
 * 2. One separator several times: grouping only (`1,234,567`).
 * 3. One separator once, and it CANNOT be grouping (not exactly three digits
 *    after it, or more than three digits or a leading zero before it):
 *    decimal (`12,5`, `1234,5`, `0,125`).
 * 4. One separator once between `1-3 digits` and `3 digits`: structurally
 *    both readings are possible. The locale decides: if it is its decimal separator,
 *    decimal (`1,234` in `uk` -> 1.234); if it is its grouping separator,
 *    **ambiguous**, rejection (`1,234` in `en`). A dot that is not grouping in the locale
 *    is invariant notation (this is how the grid itself copies, `cellText`), i.e.
 *    decimal; a comma that is neither in the locale is ambiguous.
 *
 * ⚠ The default locale is `formatLocale()`: the same one the grid formats with.
 */
export function readNumber(raw: string, locale: string = formatLocale()): NumberReading {
  // ⛔ T2-10: a space inside is thousands grouping only (`1 234 567`); `1 2` used to silently become 12 (as on the server).
  const trimmed = raw.trim();
  if (/\s/.test(trimmed) && !/^[+-]?\d{1,3}(?:\s\d{3})+(?:[.,]\d+)?(?:[eE][+-]?\d+)?$/.test(trimmed)) {
    return { kind: 'text' };
  }

  const stripped = trimmed.replace(/\s/g, '');
  if (stripped.length === 0) return { kind: 'text' };

  const match =/^([+-]?)([\d.,]+)(?:[eE]([+-]?\d+))?$/.exec(stripped);
  if (match === null) return { kind: 'text' };

  const sign = match[1] ?? '';
  const mantissa = match[2] ?? '';
  const exponent = match[3] === undefined ? '' : `e${match[3]}`;

  // `.5` / `,5` is a number (0.5), as on the server, but only with the locale's decimal separator (a dot without
  // grouping is invariant notation); `1.`, `1,` are not numbers.
  const lead = /^([.,])(\d+)$/.exec(mantissa);
  if (lead !== null) {
    const { group: leadGroup, decimal: leadDecimal } = separatorsOf(locale);
    const separator = lead[1];
    const ok = separator === leadDecimal || (separator === '.' && leadGroup !== '.');

    return ok ? { kind: 'number', text: `${sign}0.${lead[2] ?? ''}${exponent}` } : { kind: 'text' };
  }

  if (!/^\d/.test(mantissa) || !/\d$/.test(mantissa)) return { kind: 'text' };

  const number = (int: string, frac: string): NumberReading => ({
    kind: 'number',
    text: `${sign}${int}${frac.length > 0 ? `.${frac}` : ''}${exponent}`,
  });

  const commas = mantissa.split(',').length - 1;
  const dots = mantissa.split('.').length - 1;

  if (commas === 0 && dots === 0) return number(mantissa, '');

  if (commas > 0 && dots > 0) {
    const last = Math.max(mantissa.lastIndexOf(','), mantissa.lastIndexOf('.'));
    const decimal = mantissa.charAt(last);
    const group = decimal === ',' ? '.' : ',';
    if ((decimal === ',' ? commas : dots) !== 1) return { kind: 'text' };

    const int = mantissa.slice(0, last);
    if (!isGrouped(int, group)) return { kind: 'text' };

    return number(int.split(group).join(''), mantissa.slice(last + 1));
  }

  const separator = commas > 0 ? ',' : '.';

  if (commas + dots > 1) {
    return isGrouped(mantissa, separator)
      ? number(mantissa.split(separator).join(''), '')
      : { kind: 'text' };
  }

  const at = mantissa.indexOf(separator);
  const before = mantissa.slice(0, at);
  const after = mantissa.slice(at + 1);

  const canBeGroup = after.length === 3 && /^[1-9]\d{0,2}$/.test(before);
  if (!canBeGroup) return number(before, after);

  const { group, decimal } = separatorsOf(locale);

  if (separator === decimal) return number(before, after);
  if (separator === '.' && group !== '.') return number(before, after);

  return {
    kind: 'ambiguous',
    asGroup: `${sign}${before}${after}${exponent}`,
    asDecimal: `${sign}${before}.${after}${exponent}`,
  };
}

/**
 * Parses a number taking the interface locale into account (rules in `readNumber`).
 *
 * ⚠ A comma as decimal separator is the norm for uk/ru/kz, and Excel puts into the clipboard
 * exactly what it shows. Reading "12,5" as text means a `Decimal`-type column
 * would silently receive a string and fail validation only after sending.
 *
 * ⛔ Ambiguous (`1,234` in `en`) gives `null`, not a number: a guessed reading
 * silently changes the value by a factor of a thousand. Paste rejects this with an explanation
 * (`planPaste`).
 */
export function parseNumber(raw: string, locale: string = formatLocale()): number | null {
  const reading = readNumber(raw, locale);
  if (reading.kind !== 'number') return null;

  const value = Number(reading.text);

  return Number.isFinite(value) ? value : null;
}

/** The cell into which the pasted value lands. */
interface PasteTarget {
  rowKey: string;
  columnCode: string;
  value: string;
}

/** A cell that cannot be pasted into, and the reason. */
export interface PasteRejection {
  rowKey: string;
  columnCode: string;
  reason: string;
  /**
   * Why rejected: `guard` is permissions/"calculated by the system"/closed cell;
   * `ambiguous` means the number reads in two ways (T5-04: the window intro must
   * name exactly this reason, not "read-only").
   */
  kind: 'guard' | 'ambiguous';
}

/** Result of laying the clipboard out over the grid. */
interface PastePlan {
  /** What will be written; empty if there is at least one denied cell. */
  targets: PasteTarget[];
  /** Denied cells with reasons: shown to the user. */
  rejected: PasteRejection[];
  /**
   * F6-03: how many clipboard rows did not fit below the table and how many columns
   * to the right. They are not pasted (paste does not create rows that do not exist in
   * the document), but they do not vanish silently: the person is told how many were dropped.
   */
  clipped: { rows: number; columns: number };
}

/** Whether the cell can be written to, and if not, why. */
type CellGuard = (rowKey: string, columnCode: string) => string | null;

/**
 * Denial reason for an ambiguous number; `null` means the value is unambiguous.
 *
 * ⛔ Ambiguous is NOT guessed: `1,234` in the English interface is both
 * "one thousand two hundred thirty-four" and "one and two hundred thirty-four
 * thousandths", and any choice silently corrupts data by a factor of a thousand. The person sees
 * both readings and pastes an unambiguous notation.
 */
function ambiguityOf(value: string, locale: string): string | null {
  // ⚠ Without a comma there is no ambiguity (a dot is ambiguous only where it is
  // grouping, so both are checked). The fast exit holds ФВ-14.4
  // (500×60 in < 200 ms): in the full suite under load, full parsing of
  // every cell took 492 ms.
  if (!value.includes(',') && !value.includes('.')) return null;

  const reading = readNumber(value, locale);
  if (reading.kind !== 'ambiguous') return null;

  return t('grid.pasteAmbiguousNumber', {
    value: value.trim(),
    asGroup: reading.asGroup,
    asDecimal: reading.asDecimal,
  });
}

/**
 * Lays the clipboard out over the grid starting from the anchor cell.
 *
 * ⛔ **The presence of even one denied cell rejects the WHOLE batch.** Partial
 * application is forbidden at the API level (B04 §2.3), and the UI must not imitate it:
 * otherwise the user would see "pasted" and not notice that half of the
 * numbers did not land.
 *
 * ⛔ A denied cell also includes a cell with an AMBIGUOUS number (`readNumber`):
 * it is rejected the same way, with an explanation, and is not pasted
 * as a guessed value.
 *
 * ⚠ `isNumericColumn` narrows the ambiguity check to numeric columns.
 * Without it ALL columns are checked: it is safer to reject `1,234` in a
 * text column than to silently write `1.234` into a decimal one.
 *
 * ⚠ A clipboard larger than the grid is clipped, which is normal Excel behavior:
 * pasting at the corner of a table must not create rows that do not exist in the document.
 * ⛔ F6-03: but NOT silently. Before, the person saw "pasted" and did not notice that
 * two thirds of the copied rows did not land, exactly the consequence for which
 * the whole batch is rejected above. How many were dropped is in `clipped`.
 */
export function planPaste(
  matrix: ClipboardMatrix,
  rowKeys: readonly string[],
  columnCodes: readonly string[],
  anchor: { rowIndex: number; columnIndex: number },
  guard: CellGuard,
  isNumericColumn: (columnCode: string) => boolean = () => true,
  locale: string = formatLocale(),
): PastePlan {
  const targets: PasteTarget[] = [];
  const rejected: PasteRejection[] = [];

  for (let r = 0; r < matrix.length; r++) {
    const rowKey = rowKeys[anchor.rowIndex + r];
    if (rowKey === undefined) break;

    const row = matrix[r] ?? [];

    for (let c = 0; c < row.length; c++) {
      const columnCode = columnCodes[anchor.columnIndex + c];
      if (columnCode === undefined) break;

      const value = row[c] ?? '';
      const guarded = guard(rowKey, columnCode);
      const ambiguous =
        guarded === null && isNumericColumn(columnCode) ? ambiguityOf(value, locale) : null;

      if (guarded !== null) {
        rejected.push({ rowKey, columnCode, reason: guarded, kind: 'guard' });
        continue;
      }

      if (ambiguous !== null) {
        rejected.push({ rowKey, columnCode, reason: ambiguous, kind: 'ambiguous' });
        continue;
      }

      targets.push({ rowKey, columnCode, value });
    }
  }

  // ⚠ Counted from the clipboard, not from the loop: the loop stops at the edge of the table.
  const clipped = {
    rows: Math.max(0, anchor.rowIndex + matrix.length - rowKeys.length),
    columns: Math.max(
      0,
      anchor.columnIndex + matrix.reduce((widest, row) => Math.max(widest, row.length), 0) - columnCodes.length,
    ),
  };

  return rejected.length > 0 ? { targets: [], rejected, clipped } : { targets, rejected, clipped };
}

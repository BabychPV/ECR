import { numberLocale } from '@/shared/format';

// Apart from `clipboard.ts` (grid chunk budget): typing a number needs the reading rules, laying out a paste is loaded separately.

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
 * cell (500×60 in FR-14.4), and `formatToParts` reads ICU data each time.
 */
const separatorsByLocale = new Map<string, Separators>();

/**
 * Locale separators come from the same `Intl.NumberFormat` the grid uses to SHOW
 * numbers (`formatDecimal` -> `numberLocale()`). One source of truth: what the grid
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
 * ⚠ The default locale is `numberLocale()`: the same one the grid formats with.
 */
export function readNumber(raw: string, locale: string = numberLocale()): NumberReading {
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
export function parseNumber(raw: string, locale: string = numberLocale()): number | null {
  const reading = readNumber(raw, locale);
  if (reading.kind !== 'number') return null;

  const value = Number(reading.text);

  return Number.isFinite(value) ? value : null;
}

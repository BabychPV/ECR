import type { ColumnDto } from '@/api/types';
import { numberLocale } from '@/shared/format';
import { readNumber } from './numberReading';

/**
 * Rounding on paste (`FR-9.16c`, `D-116`).
 *
 * ⛔ Rounds **paste only**. Manual input and the API do not get
 * extra digits rounded: there it is an author error, and the server rejects it with code
 * `ECR-CELL-0422`. Pasting from Excel constantly brings extra digits -
 * the customer's sheet computes in its formulas at full precision - and rejecting
 * hundreds of cells would make the **main input path** unusable.
 *
 * ⚠ So rounding happens on the CLIENT, before sending. The server stays
 * strict and rounds nothing silently: the rule "never round silently
 * anywhere" is met by the user seeing the marker and counter immediately.
 *
 * ⛔ The whole rounding path is STRING-based: neither `10 ** scale` nor `Number(...)`.
 * Until 2026-09-20 this multiplied by `10 ** scale`, and at `scale = 16` the multiplier
 * (10^16) exceeds `Number.MAX_SAFE_INTEGER` (9 007 199 254 740 991) -
 * the shifted value lost whole units, so rounding silently produced a different
 * number. `decimal(25,16)` is not exotic: the intermediate gas-composition columns
 * are declared at exactly this scale (`NumericPolicy.OutputScale`, comment).
 */

/** A cell whose value was changed by rounding. */
export interface RoundedCell {
  rowKey: string;
  columnCode: string;
  /** What was in the buffer. */
  original: string;
  /**
   * What will go to the server.
   *
   * ✎ 2026-09-21: debt closed. This used to be a NUMBER with the explanation "the contract
   * does not yet accept decimal as a string", and `DocumentGrid` did `Number(...)` at the
   * send boundary - so the whole string rounding path ended
   * by returning to `double` one step before the network. After `e470777a` the server
   * accepts and returns `decimal` as a string (`PatchCell.value` is `unknown`), so the
   * string goes as is, and there is no second point of precision loss.
   */
  applied: string;
}

/**
 * Rounds a value to the column scale.
 *
 * Input is text, **as it came from the buffer**; output is the rounded
 * value string or `null`.
 *
 * ⛔ Not `number`: `Number(text)` would already have been applied, and `double` holds
 * ~15-17 significant digits - rounding it to 16 decimal places is meaningless.
 * A string lets us show exactly what the user entered.
 *
 * ⚠ Returns `null` when there is nothing to round: the column is not decimal, the scale
 * is not set, the value is not a number, or it already fits the scale. `null`
 * means exactly "nothing changed", and the caller sets no markers -
 * a marker only on CHANGED cells, otherwise the counter loses its meaning.
 */
export function roundToScale(
  text: string,
  column: ColumnDto,
  locale: string = numberLocale(),
): string | null {
  if (column.dataType !== 'Decimal') return null;

  const scale = column.scale;
  if (scale === null || scale === undefined) return null;

  return roundDecimalText(text, scale, locale);
}

/**
 * The core of `roundToScale` without column binding: text -> rounded to `scale`
 * digits (AwayFromZero), purely string-based. `null` - already in scale or not a number.
 *
 * ⚠ Shared by input (`roundToScale`, `Decimal` only) and DISPLAY
 * (`cellDisplay`, all numeric types with `scale`) - one rule, not two copies.
 */
function roundDecimalText(
  text: string,
  scale: number,
  locale: string = numberLocale(),
): string | null {
  if (!Number.isInteger(scale) || scale < 0) return null;

  const parts = parseDecimal(text, locale);
  if (parts === null) return null;

  // ⚠ The fractional part is already without trailing zeros, so "digits no more than the
  // scale" is exactly "already in scale": `12.3400` at scale 2 is unchanged
  // and gets no marker. Otherwise half of a paste from Excel, which readily appends
  // zeros to the column format, would light up as "rounded".
  if (parts.frac.length <= scale) return null;

  return roundHalfAwayFromZero(parts, scale);
}

/** Parsed decimal: sign and two digit groups, the point between them. */
interface DecimalParts {
  /** `'-'` or an empty string. */
  sign: string;
  /** Integer part without leading zeros, at least `'0'`. */
  int: string;
  /** Fractional part without trailing zeros, possibly empty. */
  frac: string;
}

/**
 * The largest exponent that is expanded into positional notation.
 *
 * ⚠ Not a guard against "weird input" but memory protection: `1e+1000000` would expand
 * into a million zeros. 400 comfortably covers the `double` range (~1e308), beyond
 * which `parseNumber` (`clipboard.ts`) returns `null` anyway.
 */
const MaxExponent = 400;

/**
 * Parses buffer text into a decimal without losing digits.
 *
 * ⚠ Normalisation is THE SAME function as in `parseNumber` (`readNumber`,
 * `clipboard.ts`), through which the same text passes in `coerce`: spaces
 * (including non-breaking) are dropped, comma and point are read per the separators of the
 * UI locale. The two must not diverge: a value that `coerce` considers a number but
 * rounding does not would go to the server unrounded and get
 * `ECR-CELL-0422` on the main input path.
 *
 * ⛔ So `'1,5'` is NOT rejected here (a refinement of the original spec, where
 * the comma was in the "not a number" list): a uk-UA sheet writes decimals with a comma,
 * and `parseNumber` already accepts it. Rejected: `'abc'`, empty string,
 * `'1.2,3'`, `'1.'`, `'.5'`, `Infinity`/`NaN` - everything `parseNumber` rejects.
 *
 * ⚠ Exponential notation is SUPPORTED: Excel shows large and small numbers exactly
 * that way, `parseNumber` accepts it, and silently leaving such cells
 * unrounded would mean rejection on the server. The exponent is expanded
 * by shifting the decimal point - also purely string-based.
 */
function parseDecimal(text: string, locale: string): DecimalParts | null {
  // ⛔ Separators follow the UI locale, via the same `readNumber` as
  // `parseNumber`: until 2026-09-28 this had "a single comma is decimal", and
  // `1,234` from en-US Excel was rounded as `1.234`. Ambiguous - not a number.
  const reading = readNumber(text, locale);
  if (reading.kind !== 'number') return null;

  const normalized = reading.text;

  const match = /^([+-]?)(\d+)(?:\.(\d+))?(?:[eE]([+-]?\d+))?$/.exec(normalized);
  if (match === null) return null;

  const digits = (match[2] ?? '') + (match[3] ?? '');
  const exponent = match[4] === undefined ? 0 : Number(match[4]);
  if (!Number.isInteger(exponent) || Math.abs(exponent) > MaxExponent) return null;

  // Position of the decimal point in `digits` after shifting by the exponent.
  const point = (match[2] ?? '').length + exponent;

  let int: string;
  let frac: string;

  if (point <= 0) {
    int = '0';
    frac = '0'.repeat(-point) + digits;
  } else if (point >= digits.length) {
    int = digits + '0'.repeat(point - digits.length);
    frac = '';
  } else {
    int = digits.slice(0, point);
    frac = digits.slice(point);
  }

  return {
    sign: match[1] === '-' ? '-' : '',
    int: int.replace(/^0+(?=\d)/, ''),
    frac: frac.replace(/0+$/, ''),
  };
}

/**
 * Operator or buffer input -> a decimal NOTATION accepted by the contract.
 *
 * ⛔ Placed here, not next to `normalizeDecimal` (`shared/format/decimal.ts`),
 * and this is a responsibility boundary, not a convenience. That canon describes the WIRE: the server
 * prints `decimal` in the invariant culture, so there are no commas, no thousands
 * spaces, no exponents - and it deliberately rejects them. But in an Excel buffer
 * all three occur daily. So whoever reads the input expands them - this file,
 * where the needed parsing already existed for rounding.
 *
 * ⚠ The `parseDecimal` result is already canonical (leading zeros of the integer part and trailing zeros of the
 * fraction trimmed), so `normalizeDecimal` over it would be identity: the two
 * functions must produce the same canon, and this is asserted in a test, not
 * agreed by convention.
 *
 * @returns A decimal notation without an exponent; `null` - the input is not a number.
 */
export function decimalTextOf(text: string, locale: string = numberLocale()): string | null {
  const quick = quickDecimalText(text);
  if (quick !== undefined) return quick;

  const parts = parseDecimal(text, locale);

  return parts === null ? null : magnitudeOf(parts);
}

const CanonicalShape = /^(-?)(0|[1-9]\d*)(?:\.(\d+))?$/;

/**
 * Fast path for notation the server returns anyway: `-?digits[.digits]`, no
 * spaces, comma, plus or exponent (`P2`: on 232x500 cells parsing via
 * `readNumber`/`parseDecimal` ate hundreds of milliseconds before the first visible cell).
 *
 * ⛔ The result is IDENTICAL to the slow path, not "similar": the same canon (leading
 * zeros of the integer part trimmed by regex, trailing zeros of the fraction here, `-0` -> `0`). The only
 * structurally ambiguous form is `1-3 digits`.`3 digits`, where the locale decides
 * (`readNumber`, rule 4); the fast path does NOT touch it (`undefined`). Test
 * `rounding.test.ts` compares both paths on random strings in several locales.
 *
 * @returns `undefined` - not a fast form, compute via the slow path.
 */
function quickDecimalText(text: string): string | undefined {
  const match = CanonicalShape.exec(text);
  if (match === null) return undefined;

  const sign = match[1] ?? '';
  const int = match[2] ?? '';
  const rawFrac = match[3];

  if (rawFrac !== undefined && rawFrac.length === 3 && int.length <= 3 && int !== '0') return undefined;

  const frac = rawFrac === undefined ? '' : rawFrac.replace(/0+$/, '');
  const magnitude = frac.length > 0 ? `${int}.${frac}` : int;

  return magnitude === '0' ? '0' : sign + magnitude;
}

/** Sign and digits into one string; `-0` reduces to `0`. */
function magnitudeOf(parts: DecimalParts): string {
  const magnitude = parts.frac.length > 0 ? `${parts.int}.${parts.frac}` : parts.int;

  // ⚠ `-0.4` at scale 0 gives `0`, not `-0`: `decimal` has no negative zero,
  // so the sign would only add noise to both the "rounded" marker and the comparison.
  return magnitude === '0' ? '0' : parts.sign + magnitude;
}

/**
 * "Half away from zero" rounding - the same rule as on the server
 * (`ColumnDef.Validate`: `decimal.Round(dec, scale, MidpointRounding.AwayFromZero)`).
 *
 * ⛔ NOT "half up" and not `Math.round`: both round -2.5 to -2
 * (toward +inf), while .NET rounds to -3. A one-digit difference on a negative value means
 * the client would send a number the server considers unrounded, and the paste
 * would be rejected where it should pass. So the FIRST discarded digit
 * of the absolute value decides, and the sign is reattached afterwards.
 *
 * ⚠ No `Number.EPSILON`: the correction was needed precisely because
 * `1.005 * 100` in double precision gives `100.49999999999999`. There is no multiplication
 * here - digits are taken from the text as is.
 */
function roundHalfAwayFromZero(parts: DecimalParts, scale: number): string {
  const kept = parts.frac.slice(0, scale);
  const dropped = parts.frac.slice(scale);

  const digits = dropped.charAt(0) >= '5'
    ? increment(parts.int + kept)
    : parts.int + kept;

  const cut = digits.length - scale;

  return magnitudeOf({
    sign: parts.sign,
    int: digits.slice(0, cut).replace(/^0+(?=\d)/, ''),
    frac: digits.slice(cut).replace(/0+$/, ''),
  });
}

/** Adds one to a digit string; `'999'` -> `'1000'`. */
function increment(digits: string): string {
  const out = digits.split('');

  for (let i = out.length - 1; i >= 0; i--) {
    const digit = out[i] ?? '0';

    if (digit === '9') {
      out[i] = '0';
      continue;
    }

    out[i] = String(Number(digit) + 1);
    return out.join('');
  }

  return `1${out.join('')}`;
}

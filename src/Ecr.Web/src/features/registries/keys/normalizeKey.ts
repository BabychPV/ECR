/**
 * The canonical string of a composite registry key — the client twin
 * `src/Ecr.Domain/Services/RegistryKeyNormalizer.cs` (FEATURE-REGISTRY-TABLES
 * §4.2, `D-152`).
 *
 * ⛔ Both implementations are run against ONE fixture
 * `tests/Ecr.TestKit/Fixtures/registry-key-normalization.json`. A divergence
 * would mean the grid highlights a duplicate the server does not see, or stays silent
 * where the server will answer 409.
 *
 * ⚠ The hash is deliberately NOT computed on the client. For finding duplicates in the grid it is enough to
 * compare the canonical strings, while `crypto.subtle.digest` is asynchronous and would make
 * every row check asynchronous. The hash is a storage detail (`KeyHash
 * binary(32)`); that the client canonical string hashes to the same hash
 * is checked by the fixture test.
 */

/** Part type — the name of the `CellDataType` member on the server. */
export type KeyPartType = 'String' | 'Int' | 'Decimal' | 'Bool' | 'Date' | 'Lookup' | 'Unit';

/**
 * Part value. Numbers — as a string or `bigint`: `decimal(34,16)` and `long`
 * do not fit into `number` without losing digits. Date — `yyyy-MM-dd[T…]`.
 * `Lookup`/`Unit` — the target id. `null`/`undefined` — no value.
 */
export type KeyPartValue = string | number | bigint | boolean | null | undefined;

export interface KeyPart {
  readonly type: KeyPartType;
  readonly value: KeyPartValue;
}

/** Part separator — U+001F (unit separator), as on the server. */
export const KEY_SEPARATOR = String.fromCharCode(0x1f);

/*
 * ⚠ "Whitespace" is by Unicode categories (Cc, Zs, Zl, Zp), not `\s` or
 * `trim()`: those consider U+FEFF whitespace and do not consider U+0085, i.e.
 * they diverge from .NET. The separator U+001F is Cc too, so in a value it becomes
 * a space and does not glue two parts into one.
 */
const SPACE_RUN = /[\p{Cc}\p{Zs}\p{Zl}\p{Zp}]+/gu;
const EDGE_SPACES = /^[\p{Cc}\p{Zs}\p{Zl}\p{Zp}]+|[\p{Cc}\p{Zs}\p{Zl}\p{Zp}]+$/gu;

/*
 * `toUpperCase()` in JavaScript is a FULL case mapping (`ß` → `SS`,
 * `ﬁ` → `FI`), while `ToUpperInvariant` in .NET is simple, char to char. So
 * a result longer than one char is discarded. `ı` → `ı`: .NET deliberately does not
 * turn a dotless i into `I` in the invariant culture.
 */
const DOTLESS_I = String.fromCharCode(0x131);
const INVARIANT_UPPER_EXCEPTIONS: ReadonlyMap<string, string> = new Map([[DOTLESS_I, DOTLESS_I]]);

const NUMBER = /^([+-]?)(\d*)(?:\.(\d*))?(?:[eE]([+-]?\d+))?$/;
const DATE = /^(\d{4})-(\d{2})-(\d{2})(?:T.*)?$/;
const INTEGER = /^-?\d+$/;
const MAX_EXPONENT = 1000;

/**
 * The canonical key string: parts in field order, joined by `KEY_SEPARATOR`.
 * `null` if at least one part is empty: such a row does not
 * take part in the key check (`D-153`).
 */
export function canonicalKey(parts: readonly KeyPart[], ignoreCase = true): string | null {
  if (parts.length === 0) throw new RangeError('A key has at least one part.');

  const canonical: string[] = [];
  for (const part of parts) {
    const normalized = normalizeKeyPart(part.type, part.value, ignoreCase);
    if (normalized === null) return null;
    canonical.push(normalized);
  }
  return canonical.join(KEY_SEPARATOR);
}

/** The canonical form of one part: `tag:value`; `null` — no value. */
export function normalizeKeyPart(
  type: KeyPartType,
  value: KeyPartValue,
  ignoreCase = true,
): string | null {
  if (value === null || value === undefined) return null;

  switch (type) {
    case 'String':
      return text(value, ignoreCase);
    case 'Int':
    case 'Decimal':
      return `N:${number(value)}`;
    case 'Bool':
      if (typeof value !== 'boolean') throw mismatch(type, value);
      return value ? 'B:1' : 'B:0';
    case 'Date':
      return `D:${date(value)}`;
    case 'Lookup':
      return `L:${id(value, type)}`;
    case 'Unit':
      return `U:${id(value, type)}`;
    default:
      throw new TypeError(`Field type ${String(type)} cannot be a key part.`);
  }
}

function text(value: KeyPartValue, ignoreCase: boolean): string | null {
  if (typeof value !== 'string') throw mismatch('String', value);

  // Order per §4.2: NFC → trim → collapse → case.
  let result = value.normalize('NFC').replace(EDGE_SPACES, '');
  result = result.replace(SPACE_RUN, ' ');

  if (result.length === 0) return null;
  return `S:${ignoreCase ? upperInvariant(result) : result}`;
}

function upperInvariant(value: string): string {
  let result = '';
  for (const char of value) {
    const upper = INVARIANT_UPPER_EXCEPTIONS.get(char) ?? char.toUpperCase();
    result += [...upper].length === 1 ? upper : char;
  }
  return result;
}

/** An invariant decimal without trailing zeros and without an exponent; `-0` → `0`. */
function number(value: KeyPartValue): string {
  let literal: string;
  if (typeof value === 'string') literal = value;
  else if (typeof value === 'bigint') literal = value.toString();
  else if (typeof value === 'number' && Number.isFinite(value)) literal = String(value);
  else throw mismatch('Decimal', value);

  const match = NUMBER.exec(literal);
  const whole = match?.[2] ?? '';
  const fraction = match?.[3] ?? '';
  if (match === null || whole.length + fraction.length === 0) throw mismatch('Decimal', value);

  const exponent = Number(match[4] ?? '0');
  if (Math.abs(exponent) > MAX_EXPONENT) throw mismatch('Decimal', value);

  // Digits without the point and the point position in them: string arithmetic, because `number`
  // would lose the digits of `decimal(34,16)`.
  let digits = whole + fraction;
  let point = whole.length + exponent;
  const leading = digits.length - digits.replace(/^0+/, '').length;
  digits = digits.slice(leading);
  point -= leading;
  digits = digits.replace(/0+$/, '');
  if (digits.length === 0) return '0';

  let integer: string;
  let decimals: string;
  if (point <= 0) {
    integer = '0';
    decimals = '0'.repeat(-point) + digits;
  } else if (point >= digits.length) {
    integer = digits + '0'.repeat(point - digits.length);
    decimals = '';
  } else {
    integer = digits.slice(0, point);
    decimals = digits.slice(point);
  }

  const sign = match[1] === '-' ? '-' : '';
  return decimals.length > 0 ? `${sign}${integer}.${decimals}` : `${sign}${integer}`;
}

function date(value: KeyPartValue): string {
  const match = typeof value === 'string' ? DATE.exec(value) : null;
  if (match === null) throw mismatch('Date', value);

  const [, year = '', month = '', day = ''] = match;
  const y = Number(year);
  const m = Number(month);
  const d = Number(day);
  const leap = (y % 4 === 0 && y % 100 !== 0) || y % 400 === 0;
  const daysInMonth = [31, leap ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31][m - 1];
  if (daysInMonth === undefined || d < 1 || d > daysInMonth) throw mismatch('Date', value);

  return `${year}-${month}-${day}`;
}

function id(value: KeyPartValue, type: KeyPartType): string {
  if (typeof value === 'number' && Number.isSafeInteger(value)) return String(value);
  if (typeof value === 'bigint') return value.toString();
  if (typeof value === 'string' && INTEGER.test(value)) return BigInt(value).toString();
  throw mismatch(type, value);
}

function mismatch(type: KeyPartType, value: KeyPartValue): TypeError {
  return new TypeError(`A value ${String(value)} does not fit a ${type} key part.`);
}

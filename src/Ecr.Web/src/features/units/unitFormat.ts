import type { UnitRef } from '@/api/types';
import { localized } from '@/shared/i18n/localized';

/**
 * Human symbol from a unit code (LUX AC-23): `MJ_per_kg` → `MJ/kg`, `pct_vol` → `% vol`, `Sm3` → `Sm³`.
 *
 * ⚠ Presentation only. The code is a key in formulas and on the server and does not change; this is used when the catalog did not set
 * its own symbol (the seed puts `SymbolL10n = {"en": "<code>"}`, i.e. the symbol equals the code).
 */
export function humanizeUnitCode(code: string): string {
  return code
    .split('_per_')
    .map(humanizePart)
    .join('/');
}

const Superscripts: Readonly<Record<string, string>> = { '2': '²', '3': '³' };

function humanizePart(part: string): string {
  if (part === 'pct') return '%';
  if (part.startsWith('pct_')) return `% ${part.slice(4)}`;

  // `m2`, `m3`, `Sm3`, `Nm3`: exponent 2/3 right after letters.
  const power = /^([A-Za-z]+)([23])$/.exec(part);
  if (power !== null) return `${power[1] ?? ''}${Superscripts[power[2] ?? ''] ?? ''}`;

  return part;
}

/**
 * What a person sees as a unit: the symbol in the interface language (`°C`, `m³`); none or equal to the code — a readable
 * form of the code (`MJ/kg`), not the code itself.
 */
export function unitSymbol(unit: UnitRef): string {
  return unitSymbolOf(unit.code, localized({ values: unit.symbolL10n ?? {} }));
}

/** The same for an answer that brings the unit of a value with it (`localized` symbol). */
export function unitSymbolOf(code: string, symbol: string): string {
  return symbol === '' || symbol === code ? humanizeUnitCode(code) : symbol;
}

const normalized = (text: string): string => text.replace(/\s+/g, '').toLowerCase();

/** A unit name for the second line: empty if it repeats the code or symbol (tells the person nothing new). */
export function unitName(unit: UnitRef): string | undefined {
  const name = localized({ values: unit.nameL10n ?? {} }).trim();
  if (name === '') return undefined;

  const key = normalized(name);
  const same = [unit.code, unitSymbol(unit), humanizeUnitCode(unit.code)].some((x) => normalized(x) === key);
  return same ? undefined : name;
}

/**
 * The base unit of a DERIVED unit: derived dimensions (mass/time…) have no `isBase` flag in the catalog, and the column
 * stayed empty. It is taken from the code `<numerator>_per_<denominator>`: the numerator dimension's base / the denominator
 * dimension's base (`g_per_s` → `kg/s`). `null` — the code is not composite or the parts were not found.
 *
 * `bases` — the base code by dimension (the page's `baseUnits`); `byCode` — the catalog units.
 */
export function derivedBaseSymbol(
  unit: UnitRef,
  byCode: ReadonlyMap<string, UnitRef>,
  bases: ReadonlyMap<number, string>,
): { readonly symbol: string; readonly isSelf: boolean } | null {
  const parts = unit.code.split('_per_');
  if (parts.length !== 2) return null;

  const numerator = byCode.get(parts[0] ?? '');
  const denominator = byCode.get(parts[1] ?? '');
  if (numerator === undefined || denominator === undefined) return null;

  const numeratorBase = bases.get(numerator.dimensionId);
  const denominatorBase = bases.get(denominator.dimensionId);
  if (numeratorBase === undefined || denominatorBase === undefined) return null;

  const symbolOf = (code: string): string => {
    const found = byCode.get(code);
    return found === undefined ? humanizeUnitCode(code) : unitSymbol(found);
  };

  return {
    symbol: `${symbolOf(numeratorBase)}/${symbolOf(denominatorBase)}`,
    isSelf: numeratorBase === numerator.code && denominatorBase === denominator.code,
  };
}

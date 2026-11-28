import type { UnitRef } from '@/api/types';
import { localized } from '@/shared/i18n/localized';

/**
 * Людське позначення з коду одиниці (LUX AC-23): `MJ_per_kg` → `MJ/kg`, `pct_vol` → `% vol`, `Sm3` → `Sm³`.
 *
 * ⚠ Лише подання. Код — ключ у формулах і сервері й не змінюється; сюди звертаються тоді, коли каталог не задав
 * власного позначення (сід кладе `SymbolL10n = {"en": "<код>"}`, тобто позначення дорівнює коду).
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

  // `m2`, `m3`, `Sm3`, `Nm3`: степінь 2/3 одразу після літер.
  const power = /^([A-Za-z]+)([23])$/.exec(part);
  if (power !== null) return `${power[1] ?? ''}${Superscripts[power[2] ?? ''] ?? ''}`;

  return part;
}

/**
 * Що людина бачить як одиницю: позначення мовою інтерфейсу (`°C`, `m³`); немає або воно дорівнює коду — читабельний
 * вигляд коду (`MJ/kg`), а не сам код.
 */
export function unitSymbol(unit: UnitRef): string {
  const symbol = localized({ values: unit.symbolL10n ?? {} });
  return symbol === '' || symbol === unit.code ? humanizeUnitCode(unit.code) : symbol;
}

const normalized = (text: string): string => text.replace(/\s+/g, '').toLowerCase();

/** Назва одиниці для другого рядка: порожня, якщо повторює код чи позначення (нічого нового людині не каже). */
export function unitName(unit: UnitRef): string | undefined {
  const name = localized({ values: unit.nameL10n ?? {} }).trim();
  if (name === '') return undefined;

  const key = normalized(name);
  const same = [unit.code, unitSymbol(unit), humanizeUnitCode(unit.code)].some((x) => normalized(x) === key);
  return same ? undefined : name;
}

/**
 * Базова одиниця ПОХІДНОЇ одиниці: у похідних розмірностей (маса/час…) прапорця `isBase` у каталозі немає, і колонка
 * лишалась порожньою. Береться з коду `<чисельник>_per_<знаменник>`: база розмірності чисельника / база розмірності
 * знаменника (`g_per_s` → `kg/s`). `null` — код не складений або частини не знайдено.
 *
 * `bases` — код бази за розмірністю (`baseUnits` сторінки); `byCode` — одиниці каталогу.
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

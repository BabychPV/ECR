import type { UnitRef } from '@/api/types';
import { cached, filled, indexOf, type ListIndex } from '@/shared/lists/textIndex';
import { unitNameById } from './unitChoice';
import { unitSymbol } from './unitFormat';

const unitCache = new WeakMap<readonly UnitRef[], ListIndex>();

/** Symbols a prefix of SI is put before; compared without case. */
const Prefixed = /^(?:g|t|m|l|s|n|w|wh|j|v|va|var|a|ah|pa|bar|hz|k|mol|cal|eq|bq|gy|sv|cd|c|f|h)(?!\p{L})/iu;

/**
 * Whether two unit texts that differ in case alone are different units by the rules of SI: the case of a prefix that exists in both, milli and mega,
 * pico and peta (the server: `UnitCodeCase.cs`). A prefix starts a symbol, also in a compound (`kg/MJ`), and stands before the symbol of a unit, so `M3` is still `m3`, `PPM` is `ppm`.
 */
export function differsInPrefix(written: string, listed: string): boolean {
  return [...written.matchAll(/(?<!\p{L})[mp]/giu)].some(({ 0: prefix, index }) => prefix !== listed[index] && Prefixed.test(written.slice(index + 1)));
}

/**
 * ⚠ `mW` and `MW` are two units: the case decides first. A text that is the code of a unit means that unit (files carry codes); else the name the
 * page shows, or the symbol alone - refused when several units have it. The list is the whole catalog, so a unit that differs in case is seen in any
 * column.
 */
export const unitTextsOf = (units: readonly UnitRef[]): ListIndex =>
  cached(unitCache, units, () => {
    const codes = new Set(units.map((unit) => unit.code));

    return indexOf(
      units.map((unit) => ({
        id: unit.id,
        texts: filled([unit.code, ...[unitNameById(units, unit.id), unitSymbol(unit)].filter((text) => text === undefined || !codes.has(text))]),
        leads: [],
      })),
      differsInPrefix,
    );
  });

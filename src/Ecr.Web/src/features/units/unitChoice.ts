import type { ComboboxItem, OptionsFilter } from '@mantine/core';
import type { UnitRef } from '@/api/types';
import { dimensionLabel } from './dimensionLabel';
import { unitSymbol } from './unitFormat';

/** A unit in a list of choices. The code is not shown, but it is found by it (`findUnit`). */
export interface UnitChoice extends ComboboxItem {
  readonly code: string;
}

/** The name of a unit among others: its symbol as in the unit catalogue; a symbol that two units share is followed by the code. */
export function unitNames(units: readonly UnitRef[]): (unit: UnitRef) => string {
  const used = new Map<string, number>();
  for (const unit of units) used.set(unitSymbol(unit), (used.get(unitSymbol(unit)) ?? 0) + 1);

  return (unit) => {
    const symbol = unitSymbol(unit);
    return (used.get(symbol) ?? 0) > 1 ? `${symbol} [${unit.code}]` : symbol;
  };
}

const namesById = new WeakMap<readonly UnitRef[], ReadonlyMap<number, string>>();

/** `unitNames` by id, worked out once for a list; `undefined` - the unit is not in it. */
export function unitNameById(units: readonly UnitRef[], id: number): string | undefined {
  let names = namesById.get(units);
  if (names === undefined) {
    const nameOf = unitNames(units);
    names = new Map(units.map((unit) => [unit.id, nameOf(unit)]));
    namesById.set(units, names);
  }

  return names.get(id);
}

/** The unit a pasted text means: by its code (files carry codes), else by the name on the page or a symbol that only one unit has. */
export function pastedUnit(units: readonly UnitRef[], text: string): UnitRef | undefined {
  const wanted = text.trim().toLowerCase();
  const byCode = units.find((unit) => unit.code.toLowerCase() === wanted);
  if (byCode !== undefined) return byCode;
  const named = units.filter((unit) => unitNameById(units, unit.id)?.toLowerCase() === wanted);

  return named.length === 1 ? named[0] : undefined;
}

/** The unit catalogue as choices of a field: name and dimension, by id. */
export function unitChoices(units: readonly UnitRef[]): UnitChoice[] {
  const nameOf = unitNames(units);

  return units.map((unit) => ({ value: String(unit.id), code: unit.code, label: `${nameOf(unit)} (${dimensionLabel(unit.dimensionCode)})` }));
}

/** Written on a keyboard: `m³` is `m3`, case and spaces do not count. */
const typed = (text: string): string => text.normalize('NFKC').toLowerCase().replace(/\s+/g, '');

/** Search in a list of units: by what is shown and by the code that formulas and files use (`Sm3`, `kg_per_m3`). */
export const findUnit: OptionsFilter = ({ options, search }) => {
  const wanted = typed(search);

  return options.filter((option) => {
    if (!('value' in option)) return true;
    const { code = '' } = option as Partial<UnitChoice>;
    return typed(option.label).includes(wanted) || typed(code).includes(wanted);
  });
};

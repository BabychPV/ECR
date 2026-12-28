import type { UnitRef } from '@/api/types';
import { unitNames } from '@/features/units/unitChoice';

/** Unit labels by id (the name a unit has on every page). */
export function unitLabels(units: readonly UnitRef[]): ReadonlyMap<number, string> {
  const nameOf = unitNames(units);

  return new Map(units.map((unit) => [unit.id, nameOf(unit)]));
}

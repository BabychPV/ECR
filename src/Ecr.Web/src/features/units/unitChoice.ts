import type { UnitRef } from '@/api/types';
import { dimensionLabel } from './dimensionLabel';
import { unitSymbol } from './unitFormat';

/** A unit in a list of choices: its symbol as in the unit catalogue and in the columns, and its dimension in words. */
export function unitChoice(unit: UnitRef): string {
  return `${unitSymbol(unit)} (${dimensionLabel(unit.dimensionCode)})`;
}

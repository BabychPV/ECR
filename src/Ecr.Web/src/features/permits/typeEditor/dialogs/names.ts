import type { UnitRef } from '@/api/types';
import { DefaultLanguage, language } from '@/shared/i18n';
import { unitNames } from '@/features/units/unitChoice';
import { displayName } from './ops';

/**
 * Name in the user's language: their language → English → the first available (`displayName`).
 *
 * ⚠ The same fallback chain as in `shared/i18n/localized`, but for the dictionary
 * `{ language: text }` that `PermitTypeDto` returns (there it is a wrapper object `{ values }`).
 */
export function pickName(names: Readonly<Record<string, string>>): string {
  const lang = language();
  const exact = names[lang];
  if (exact !== undefined && exact.length > 0) return exact;

  const fallback = names[DefaultLanguage];
  if (fallback !== undefined && fallback.length > 0) return fallback;

  return displayName(names);
}

/** Unit to choose in the dialog form. */
export interface UnitOption {
  readonly id: number;
  readonly code: string;
  readonly label: string;
}

/** Code of the unit "thousand m³" that the mockup sets for month series (seed `thousand_m3`). */
export const MonthSeriesUnitCode = 'thousand_m3';

/** Units to choose: the designation in the user's language, otherwise the code. */
export function toUnitOptions(units: readonly UnitRef[]): UnitOption[] {
  const nameOf = unitNames(units);

  return units.map((unit) => ({
    id: unit.id,
    code: unit.code,
    label: nameOf(unit),
  }));
}

/** Unit of a month series; `null` if it is not in the reference. */
export function findMonthUnit(options: readonly UnitOption[]): UnitOption | null {
  return options.find((option) => option.code === MonthSeriesUnitCode) ?? null;
}

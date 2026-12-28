import type { UnitRef } from '@/api/types';
import { t } from '@/shared/i18n';
import { createListCellEditor, type ListOption } from './listCellEditor';
import { unitSymbol } from '@/features/units/unitFormat';
import { NameOnItsWay } from './LookupCellEditor';

/**
 * Cell editor `CellDataType.Unit`: choosing a unit from the registry (`R-01`).
 *
 * ⛔ Until then `Unit` had no separate editor at all: an ordinary text field into
 * which the operator typed `kg`, and the server refused "expects the identifier":
 * the cell stores the unit IDENTIFIER (`ValueUnitId`), and a person is not
 * obliged to know it. Now it is the same list editor as in `Lookup`
 * (`listCellEditor.ts`): unit code, dimension as a hint, search by both.
 *
 * ⚠ `null` means the unit list is still on its way: "loading", not an empty list.
 */
export function createUnitCellEditor(units: readonly UnitRef[] | null) {
  return createListCellEditor(
    () => ({ options: units === null ? null : unitOptionsOf(units) }),
    t('grid.unitEditorLabel'),
  );
}

/** Unit choice options: "clear" plus one per unit. */
function unitOptionsOf(units: readonly UnitRef[]): readonly ListOption[] {
  const known = optionsCache.get(units);
  if (known !== undefined) return known;

  const built: ListOption[] = [
    { value: null, label: t('grid.listClear') },
    ...units.map((unit) => ({ value: String(unit.id), label: unit.code, hint: unit.dimensionCode })),
  ];
  optionsCache.set(units, built);

  return built;
}

const optionsCache = new WeakMap<readonly UnitRef[], readonly ListOption[]>();

/**
 * Display of the unit outside editing: its code (`kg`), not the identifier.
 *
 * ⛔ Never the identifier (fx-head-preview-raw-codes): while the list is on its way (`null`) - «…», a unit that is not in it (deleted) - in words.
 */
export function unitCellDisplay(value: unknown, units: readonly UnitRef[] | null | undefined): string {
  if (value === null || value === undefined || value === '') return '';

  const id = Number(value);
  if (!Number.isFinite(id)) return String(value);

  return units === null || units === undefined ? NameOnItsWay : (codeIndexOf(units).get(id) ?? t('grid.nameUnknown'));
}

const codeCache = new WeakMap<readonly UnitRef[], ReadonlyMap<number, string>>();

function codeIndexOf(units: readonly UnitRef[]): ReadonlyMap<number, string> {
  const known = codeCache.get(units);
  if (known !== undefined) return known;

  const index = new Map(units.map((unit) => [unit.id, unit.code] as const));
  codeCache.set(units, index);

  return index;
}

/** A unit beside a number: its symbol, as in the head of a column. */
export function unitSymbolDisplay(id: number, units: readonly UnitRef[] | null | undefined): string {
  if (units === null || units === undefined) return NameOnItsWay;
  const unit = units.find((known) => known.id === id);

  return unit === undefined ? t('grid.nameUnknown') : unitSymbol(unit);
}

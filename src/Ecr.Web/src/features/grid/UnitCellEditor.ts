import type { UnitRef } from '@/api/types';
import { t } from '@/shared/i18n';
import { createListCellEditor, type ListOption } from './listCellEditor';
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

/**
 * Unit identifier by its code, for paste from Excel, where the cell
 * holds `kg`, not a number (`R-01`).
 *
 * @returns `null` means there is no such unit; then the value goes as is and the
 * server decides (`422`).
 */
export function unitIdOfCode(text: string, units: readonly UnitRef[]): number | null {
  const wanted = text.trim().toLowerCase();
  if (wanted.length === 0) return null;

  // ⛔ C1-03: an index over the unit array, not `find` for every pasted cell. The first match wins, as before.
  return idByCodeIndexOf(units).get(wanted) ?? null;
}

const idByCodeCache = new WeakMap<readonly UnitRef[], ReadonlyMap<string, number>>();

function idByCodeIndexOf(units: readonly UnitRef[]): ReadonlyMap<string, number> {
  const known = idByCodeCache.get(units);
  if (known !== undefined) return known;

  const index = new Map<string, number>();
  for (const unit of units) {
    const code = unit.code.toLowerCase();
    if (!index.has(code)) index.set(code, unit.id);
  }
  idByCodeCache.set(units, index);

  return index;
}

const codeCache = new WeakMap<readonly UnitRef[], ReadonlyMap<number, string>>();

function codeIndexOf(units: readonly UnitRef[]): ReadonlyMap<number, string> {
  const known = codeCache.get(units);
  if (known !== undefined) return known;

  const index = new Map(units.map((unit) => [unit.id, unit.code] as const));
  codeCache.set(units, index);

  return index;
}

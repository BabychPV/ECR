import { useEffect, useState } from 'react';
import type { TableSliceDto } from '@/api/types';
import type { components } from '@/api/schema';
import { t } from '@/shared/i18n';
import { manualCellOf, type FormulaManualCell } from './formulaOverride';

/**
 * ✎ D-603 (step 7): cells bound to PI on the grid - a "PI" mark, a manual value instead of PI, and reverting.
 *
 * ⚠ The edit mechanics are THE SAME as in D-461 (`formulaOverride.ts`): the server puts PI cells into
 * `formulaOverride.overridableCells`, a manual value goes into `manualCells` with `source = "Pi"`, a PATCH with a value and a reason is
 * manual, a PATCH `null` reverts to the PI value. Here only the facts for the mark and the choice of wording.
 *
 * ⚡ `CL-03`: grid callbacks are asked for EVERY visible cell. `sourceCells` is a server dictionary keyed by
 * `"{rowKey}:{columnCode}"` (O(1) hash access, no array walk); `null` - the table has no bindings (most
 * tables), and then the check costs one comparison. No extra requests.
 *
 * ⛔ Grid chunk budget (`check-bundle-budget.mjs`, `revo-grid.entry.js`): PI hint texts (numbers, dates, aggregations)
 * and PI button wording are in the lazy `piCellText.ts`. It loads only when the slice has PI cells; until then
 * the cell has a mark and a general manual-value hint, not emptiness.
 */

export type PiSourceCell = components['schemas']['CellSourceSliceDto'];

/** Lazy module of PI texts. */
export type PiText = typeof import('./piCellText');

let loaded: PiText | null = null;
let loading: Promise<PiText> | null = null;

/** PI texts if the module is already loaded (module cache), otherwise `null`. */
export function loadedPiText(): PiText | null {
  return loaded;
}

/** Loads PI texts (once per app). */
export function loadPiText(): Promise<PiText> {
  return (loading ??= import('./piCellText').then((module) => (loaded = module)));
}

/** A manual value replaces exactly PI (not a formula). */
export function isPiManual(cell: FormulaManualCell | null): boolean {
  return cell?.source === 'Pi';
}

/**
 * PI texts for the grid: loads the module only when the slice has bindings (`sourceCells`); after loading -
 * a repaint. A manual-instead-of-PI cell with no active binding before that has the general manual-value hint.
 */
export function usePiText(sources: TableSliceDto['sourceCells']): PiText | null {
  const needed = sources !== null && sources !== undefined;
  const [text, setText] = useState(loaded);

  useEffect(() => {
    if (needed && text === null) void loadPiText().then(setText);
  }, [needed, text]);

  return text;
}

/** A cell's PI binding (aggregation, window, last value) or `null`. */
export function piSourceOf(slice: Pick<TableSliceDto, 'sourceCells'>, rowKey: string, columnCode: string): PiSourceCell | null {
  return slice.sourceCells?.[`${rowKey}:${columnCode}`] ?? null;
}

/**
 * What a manual value replaces in a set of cells: only formulas, only PI, or both (dialog and button wording); `None` - nothing: the version has no
 * formula for these cells any more (point 61), so nothing comes back when the number is cleared.
 */
export type OverrideKind = 'Formula' | 'Pi' | 'Mixed' | 'None';

/** Kind of the set (`piCellText.overrideKindOf`); PI texts not loaded yet (no PI cells in the slice) - `Formula`. */
export function overrideKindOf(
  slice: Pick<TableSliceDto, 'sourceCells' | 'formulaOverride'>,
  cells: readonly { rowKey: string; columnCode: string }[],
): OverrideKind {
  if (cells.length > 0 && cells.every((cell) => manualCellOf(slice, cell.rowKey, cell.columnCode)?.source === 'None')) return 'None';

  return loaded === null ? 'Formula' : loaded.overrideKindOf(slice, cells);
}

/** Revert button label: "Clear the typed value" / "Revert formula" / "Revert to PI value" / "Revert calculated values (N)". */
export function restoreLabelOf(kind: OverrideKind, count: number): string {
  if (kind === 'None') return count > 1 ? t('grid.typed.clearMany', { count }) : t('grid.typed.clear');
  if (kind !== 'Formula' && loaded !== null) return loaded.piRestoreLabel(kind, count);

  return count > 1 ? t('grid.formulaOverride.restoreMany', { count }) : t('grid.formulaOverride.restore');
}

import { navigateToCell } from './cellNavigationPort';
import { focusedCell, lastFocusedSlice } from './focusStore';
import { key, ordered, allNeedsInput, inMonth, type NeedsInputTable } from './needsInputState';
import { isTypingOrDialogTarget, needsInputStepKey } from './shortcutKey';
import { showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';

// State and subscriptions live in `needsInputState` (light for the document route); here — the same API + traversal.
export * from './needsInputState';

/**
 * Cursor position in the traversal: the table where the cursor was last placed, and its cell; `null` — there is no cursor anywhere.
 * `from` — the table whose toolbar ‹ › was pressed (without a cursor in it — traversal from its start).
 */
function cursor(from?: { readonly tableInstanceId: number; readonly periodKey: number }): {
  readonly table: NeedsInputTable;
  readonly row: number;
  readonly column: number;
} | null {
  const last = lastFocusedSlice();
  const candidates = ordered();
  const table =
    from !== undefined
      ? candidates.find((entry) => entry.tableInstanceId === from.tableInstanceId && entry.periodKey === from.periodKey)
      : candidates.find((entry) => key(entry.tableInstanceId, entry.periodKey) === last);
  if (table === undefined) return null;
  const focused = focusedCell(table.tableInstanceId, table.periodKey);
  if (focused === null) return { table, row: -1, column: Number.MAX_SAFE_INTEGER };

  return { table, row: focused.rowIndex, column: focused.columnIndex - table.labelOffset };
}

/**
 * Go to the next (`1`) / previous (`-1`) empty required cell of the sheet. After the last in a table —
 * the first of the next table; after the last on the sheet — nothing (`false`, the caller says "no more").
 */
export function stepNeedsInput(
  step: 1 | -1,
  from?: { readonly tableInstanceId: number; readonly periodKey: number },
): boolean {
  const all = allNeedsInput();
  if (all.length === 0) return false;

  const at = cursor(from);
  const orderOf = (table: NeedsInputTable): number => ordered().indexOf(table);
  const compare = (entry: (typeof all)[number]): number => {
    if (at === null) return step > 0 ? 1 : -1;
    const tableDelta = orderOf(entry.table) - orderOf(at.table);
    if (tableDelta !== 0) return tableDelta;
    return entry.cell.rowIndex - at.row || entry.cell.columnIndex - at.column;
  };

  const target =
    step > 0 ? all.find((entry) => compare(entry) > 0) : [...all].reverse().find((entry) => compare(entry) < 0);
  if (target === undefined) return false;

  navigateToCell({
    tableDefId: target.table.tableDefId,
    tableInstanceId: target.table.tableInstanceId,
    rowKey: target.cell.rowKey,
    columnCode: target.cell.columnCode,
  });

  return true;
}

/** The first empty required cell of the sheet (Submit leads here); `false` — there are none. */
export function goToFirstNeedsInput(month: number | null = null): boolean {
  const first = allNeedsInput().find((entry) => inMonth(entry, month));
  if (first === undefined) return false;

  navigateToCell({
    tableDefId: first.table.tableDefId,
    tableInstanceId: first.table.tableInstanceId,
    rowKey: first.cell.rowKey,
    columnCode: first.cell.columnCode,
  });

  return true;
}

/**
 * F8 / Shift+F8 — ONE handler per page, even though there are dozens of grids on a sheet: the first grid sets it, the last removes it.
 * ⚠ Not from an input field, cell editor or dialog (`isTypingOrDialogTarget`): typing in the editor is not yet committed.
 */
let keyUsers = 0;

function onKey(event: KeyboardEvent): void {
  const step = needsInputStepKey(event);
  if (step === null || isTypingOrDialogTarget(event.target)) return;
  if (allNeedsInput().length === 0) return;

  event.preventDefault();
  if (!stepNeedsInput(step)) showDone(t('grid.needsInput.none'));
}

export function installNeedsInputKeys(): () => void {
  keyUsers += 1;
  if (keyUsers === 1) window.addEventListener('keydown', onKey);

  return () => {
    keyUsers -= 1;
    if (keyUsers === 0) window.removeEventListener('keydown', onKey);
  };
}

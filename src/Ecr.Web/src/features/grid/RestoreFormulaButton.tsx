import { useMemo, useState, type JSX } from 'react';
import { Button, VisuallyHidden } from '@mantine/core';
import type { TableSliceDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { showWarning } from '@/shared/ui/notify';
import { restorableCellsIn } from './formulaOverride';
import { isPlaceholderRow } from './paging/pagedSource';
import { decide } from './permissions';
import { overrideKindOf, restoreLabelOf } from './piCells';
import { columnIndexOf } from './rowIndex';
import type { GridSelection } from './selection';

type Cell = ReturnType<typeof restorableCellsIn>[number];
type Range = GridSelection['range'];

/** Most rows of one action when some of them are not loaded: they are read first and their cells are changed one by one. */
const MaxRestoreRows = 500;

interface RestoreFormulaButtonProps {
  readonly view: TableSliceDto;
  readonly readOnly: boolean;
  readonly range: Range | null;
  readonly labelOffset: number;
  /** Reads the rows `[first, last]` of `view` that are not loaded; rejects when one cannot be read or the order changed. */
  readonly readRows: (first: number, last: number) => Promise<TableSliceDto>;
  /** Gives the cells back to their formulas; `table` - the rows as they were read. `false` - the grid is left or no longer editable. */
  readonly onRestore: (cells: readonly Cell[], table?: TableSliceDto) => boolean;
}

/** ⚠ Only the cells the server lets the person write (`decide`): otherwise the button would promise what `captureEdit` will reject. */
function writable(slice: TableSliceDto, cells: readonly Cell[]): Cell[] {
  const columns = columnIndexOf(slice);

  return cells.filter((cell) => {
    const column = columns.get(cell.columnCode);
    return column !== undefined && decide(slice, cell.rowKey, column).editable;
  });
}

/**
 * ✎ D-461: "Restore formula" — the manual cells of the selection (Delete on a cell does the same).
 * ✎ D-603: manual instead of PI — "Restore value from PI" (the same PATCH `null`).
 *
 * ⛔ Paging: which cells of a row that is not loaded are manual is not known here. The button then names the number of ROWS it acts on, reads
 * them on the click and changes all of them or none; above the limit it is off and says so.
 */
export default function RestoreFormulaButton({ view, readOnly, range, labelOffset, readRows, onRestore }: RestoreFormulaButtonProps): JSX.Element | null {
  const [reading, setReading] = useState(false);
  const cells = useMemo(() => (readOnly ? [] : writable(view, restorableCellsIn(view, range, labelOffset))), [view, readOnly, range, labelOffset]);
  const first = Math.max(0, range?.fromRow ?? 0);
  const last = Math.min(view.rows.length - 1, range?.toRow ?? -1);
  const unread = useMemo(() => {
    if (readOnly || view.formulaOverride?.canOverride !== true) return false;
    for (let i = first; i <= last; i += 1) if (isPlaceholderRow(view.rows[i])) return true;

    return false;
  }, [view, readOnly, first, last]);

  if (!unread) {
    return cells.length === 0 ? null : (
      <Button variant="default" onClick={() => onRestore(cells)} data-restore-formula>
        {restoreLabelOf(overrideKindOf(view, cells), cells.length)}
      </Button>
    );
  }

  const count = last - first + 1;
  const hint = reading ? t('grid.rowLoading') : count > MaxRestoreRows ? t('grid.formulaOverride.restoreTooManyRows', { count, max: MaxRestoreRows }) : null;
  const hintId = `restore-formula-hint-${String(view.tableInstanceId)}`;
  const restore = (): void => {
    setReading(true);
    void readRows(first, last)
      .then((table) => {
        const manual = restorableCellsIn(table, range, labelOffset);
        const allowed = writable(table, manual);
        if (manual.length === 0) showWarning(t('grid.formulaOverride.restoreNothing'));
        else if (allowed.length > 0 && !onRestore(allowed, table)) showWarning(t('grid.formulaOverride.restoreRowsNotRead'));
        else if (allowed.length < manual.length) showWarning(t('grid.formulaOverride.restoredPart', { done: allowed.length, count: manual.length }));
      }, () => showWarning(t('grid.formulaOverride.restoreRowsNotRead')))
      .finally(() => setReading(false));
  };

  return (
    <>
      <Button
        variant="default"
        disabled={hint !== null}
        {...(hint === null ? {} : { title: hint, 'aria-describedby': hintId })}
        onClick={restore}
        data-restore-formula
      >
        {t('grid.formulaOverride.restoreRows', { count })}
      </Button>
      {hint !== null && <VisuallyHidden id={hintId}>{hint}</VisuallyHidden>}
    </>
  );
}

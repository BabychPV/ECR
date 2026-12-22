import { useRef } from 'react';
import type { RowDto } from '@/api/types';
import { sameCellValue } from '@/features/grid/cellValue';
import { cellKey, pendingSlice } from '@/features/grid/pendingStore';

/** What a split save says of the cell it replaces. */
export interface SplitBasis {
  readonly baseVersion: string;
  readonly expected: { readonly value: unknown };
}

interface Seen {
  readonly value: unknown;
  readonly version: string;
  /** The person's own unsaved value of the cell at that moment: its save is no change by somebody else. */
  readonly own: unknown;
}

/**
 * #1473: a dialog is open for minutes, and the table under it is re-read. The save must name the value the person SAW, not the
 * re-read one: with that the server would overwrite somebody else's number without a word.
 *
 * The first value of each cell is kept while the dialog lives. The row version follows the table only while the cell still holds that
 * value (another cell of the row was saved) or the person's own unsaved one. `null` - the row is not read yet: nothing to say.
 */
export function useSeenCells(): (
  at: { readonly tableInstanceId: number; readonly periodKey: number },
  columnCode: string,
  row: Pick<RowDto, 'rowKey' | 'rowVersion' | 'cells'> | undefined,
) => SplitBasis | null {
  const seen = useRef(new Map<string, Seen>()).current;

  return (at, columnCode, row) => {
    if (row === undefined) return null;
    const now: unknown = row.cells[columnCode] ?? null;
    const cell = cellKey({ rowKey: row.rowKey, columnCode });
    const id = `${String(at.tableInstanceId)}:${cell}`;
    let first = seen.get(id);
    if (first === undefined) {
      const held = pendingSlice(at.tableInstanceId, at.periodKey).get(cell);
      first = { value: now, version: row.rowVersion, own: held === undefined ? now : held.isEmpty ? null : held.value };
      seen.set(id, first);
    }

    return sameCellValue(now, first.value) || sameCellValue(now, first.own)
      ? { baseVersion: row.rowVersion, expected: { value: now } }
      : { baseVersion: first.version, expected: { value: first.value } };
  };
}

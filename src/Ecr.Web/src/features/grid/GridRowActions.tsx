import type { JSX } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import type { RowLockDto } from '@/features/documents/rowLocks/api';
import { RowLockControl } from '@/features/rowLocks/RowLockControl';
import type { LockTable } from '@/features/rowLocks/rowLockModel';
import { DeleteRowControl } from './DeleteRowControl';

export interface GridRowActionsProps {
  readonly documentId: number;
  readonly periodKey: number;
  readonly tableInstanceId: number;
  readonly slice: TableSliceDto;
  /** Row order of a server filter or sort; `null` - the table's own. */
  readonly order: readonly string[] | null;
  /** All rows of the table, without a filter/sort view: "Row N" is the document number. */
  readonly documentRows: readonly { readonly rowKey: string }[] | undefined;
  readonly canDelete: boolean;
  readonly onDeleted: () => void;
  /** `null` - the table has no row locks. */
  readonly lockTable: LockTable | null;
  readonly locks: readonly RowLockDto[];
}

/** "Delete row" and "Lock rows…": a lazy chunk (grid chunk budget); until it is there - `GridRowActionsPlaceholder`. */
export default function GridRowActions({ documentId, periodKey, tableInstanceId, slice, order, documentRows, canDelete, onDeleted, lockTable, locks }: GridRowActionsProps): JSX.Element {
  const client = useQueryClient();

  return (
    <>
      {/* ✎ D3-A: deleting a user-added row (acts on the row of the focused cell); confirmation in
          the component itself. The same visibility predicate as "Add row". */}
      {canDelete && (
        <DeleteRowControl documentId={documentId} tableInstanceId={tableInstanceId} periodKey={periodKey} slice={slice} documentRows={documentRows} onDeleted={onDeleted} />
      )}

      {/* ✎ B139 (B75): "Lock rows…" (the `Document.RowLock` right) and the list of table locks. Does not depend
          on the sheet state: locking is a mechanism separate from approval (templates "without submission"). */}
      {lockTable !== null && (
        <RowLockControl
          documentId={documentId}
          periodKey={periodKey}
          tableInstanceId={tableInstanceId}
          table={lockTable}
          slice={slice}
          locks={locks}
          readRows={(first, last) =>
            import('./paging/loadRange').then((module) =>
              module.readRange(client, documentId, { tableInstanceId, periodKey }, slice, order, first, last, new AbortController().signal))
          }
        />
      )}
    </>
  );
}

import { Suspense, useState, type JSX } from 'react';
import { Button, VisuallyHidden } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { DocumentSummary, RowDto, TableSliceDto } from '@/api/types';
import type { RowLockDto } from '@/features/documents/rowLocks/api';
import { useFocusedCell } from '@/features/grid/focusStore';
import { useSelectedRange } from '@/features/grid/selectionStore';
import { rowDisplayName } from '@/features/permits/history/rowName';
import { t } from '@/shared/i18n';
import { showWarning } from '@/shared/ui/notify';
import { useSession } from '@/shared/session/useSession';
import { mayLockRows } from './mayLockRows';
import { activeLocksByRow, MaxLockRows, pickedRowKeys, type LockTable } from './rowLockModel';
import { useRowLocksRefresh } from './useRowLocks';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

// ⛔ D-132: the dialog and the list are separate chunks, on first open (the document grid does not pull them).
const RowLockDialog = lazyPart(() => import('./RowLockDialog'), DialogNotLoaded);
const RowLocksPanel = lazyPart(() => import('./RowLocksPanel'), DialogNotLoaded);

export { mayLockRows, RowLockPermission } from './mayLockRows';

interface RowLockControlProps {
  readonly documentId: number;
  readonly periodKey: number;
  readonly tableInstanceId: number;
  readonly table: LockTable;
  readonly slice: TableSliceDto;
  /** Locks of this table (current and not yet started). */
  readonly locks: readonly RowLockDto[];
  /** Reads the rows `[first, last]` of `slice` that are not loaded; absent - such rows cannot be locked until they are here. */
  readonly readRows?: (first: number, last: number) => Promise<readonly RowDto[]>;
}

/**
 * ✎ B139 (B75): row locking actions in the grid button row.
 *
 * - «Lock rows…» — by the server's `canLockRows` decision in the document card (`mayLockRows`); acts on the selected
 *   rows (a range or the row of the focused cell). Without a selection the button is disabled with a reason (also visible to a screen reader).
 * - «Locked rows: N» — the table's lock list with «Unlock»; only when there are locks.
 */
export function RowLockControl({ documentId, periodKey, tableInstanceId, table, slice, locks, readRows }: RowLockControlProps): JSX.Element | null {
  const session = useSession();
  /*
   * ✎ B143: the card (`GET /documents/{id}?periodKey=`) is loaded by `DocumentPage` under the same key; here only a
   * SUBSCRIPTION to the cache (`enabled: false`, no request of its own), so the button appears as soon as the card arrives and
   * follows it after a period change or invalidation.
   */
  const card = useQuery<DocumentSummary>({ queryKey: queryKeys.document.summary(documentId, periodKey), enabled: false });
  const allowed = mayLockRows(card.data?.canLockRows, session.data);
  const focus = useFocusedCell(tableInstanceId, periodKey);
  const range = useSelectedRange(tableInstanceId, periodKey);
  const [open, setOpen] = useState<'lock' | 'list' | null>(null);
  // The selected rows as they were read for the dialog: scrolling behind it changes nothing in it.
  const [read, setRead] = useState<readonly RowDto[] | null>(null);
  const [reading, setReading] = useState(false);
  const refreshLocks = useRowLocksRefresh(documentId, periodKey);

  if (!allowed && locks.length === 0) return null;

  const picked = read?.map((row) => row.rowKey) ?? pickedRowKeys(slice.rows, range, focus?.rowIndex ?? null);
  // ✎ Paging: the selection reaches rows not loaded yet (no key) - they are read on the click, so that all of it is locked or none.
  const waiting = picked.includes('');
  const hint =
    reading || (waiting && readRows === undefined)
      ? t('grid.rowLoading')
      : picked.length === 0
        ? t('rowLock.pickHint')
        : picked.length > MaxLockRows
          ? t('rowLock.tooManyRows', { count: picked.length, max: MaxLockRows })
          : null;
  const hintId = `row-lock-hint-${String(tableInstanceId)}`;
  const named = read === null ? slice : { ...slice, rows: [...read] };
  const rowName = (rowKey: string): string => rowDisplayName(named, rowKey);
  const openLock = (): void => {
    if (!waiting || readRows === undefined) {
      setOpen('lock');

      return;
    }
    const first = Math.max(0, range?.fromRow ?? focus?.rowIndex ?? 0);
    setReading(true);
    void readRows(first, first + picked.length - 1)
      .then((rows) => {
        setRead(rows);
        setOpen('lock');
      }, () => showWarning(t('rowLock.rowsNotRead')))
      .finally(() => setReading(false));
  };

  return (
    <>
      {allowed && (
        <Button
          variant="default"
          disabled={hint !== null}
          {...(hint !== null ? { title: hint, 'aria-describedby': hintId } : {})}
          onClick={() => {
            if (hint === null) openLock();
          }}
          data-row-lock-open
        >
          {t('rowLock.lockAction')}
        </Button>
      )}
      {allowed && hint !== null && <VisuallyHidden id={hintId}>{hint}</VisuallyHidden>}

      {locks.length > 0 && (
        <Button variant="subtle" onClick={() => setOpen('list')} data-row-locks-open data-row-locks-count={locks.length}>
          {t('rowLock.listAction', { count: locks.length })}
        </Button>
      )}

      <Suspense fallback={null}>
        {open === 'lock' && (
          <RowLockDialog
            documentId={documentId}
            periodKey={periodKey}
            table={table}
            rows={picked.map((rowKey) => ({ rowKey, label: rowName(rowKey) }))}
            existingLocks={picked.flatMap((rowKey) => {
              const existing = activeLocksByRow(locks, table).get(rowKey);

              return existing === undefined ? [] : [existing];
            })}
            onClose={() => {
              setOpen(null);
              setRead(null);
            }}
            refresh={refreshLocks}
          />
        )}
        {open === 'list' && (
          <RowLocksPanel
            documentId={documentId}
            periodKey={periodKey}
            locks={locks}
            rowName={rowName}
            onClose={() => setOpen(null)}
          />
        )}
      </Suspense>
    </>
  );
}

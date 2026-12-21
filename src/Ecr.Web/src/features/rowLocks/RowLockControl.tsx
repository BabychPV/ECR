import { lazy, Suspense, useState, type JSX } from 'react';
import { Button, VisuallyHidden } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { DocumentSummary, TableSliceDto } from '@/api/types';
import type { RowLockDto } from '@/features/documents/rowLocks/api';
import { useFocusedCell } from '@/features/grid/focusStore';
import { useSelectedRange } from '@/features/grid/selectionStore';
import { rowDisplayName } from '@/features/permits/history/rowName';
import { t } from '@/shared/i18n';
import { can, useSession, type MeDto } from '@/shared/session/useSession';
import { activeLocksByRow, pickedRowKeys, type LockTable } from './rowLockModel';
import { useRowLocksRefresh } from './useRowLocks';

// ⛔ D-132: the dialog and the list are separate chunks, on first open (the document grid does not pull them).
const RowLockDialog = lazy(() => import('./RowLockDialog'));
const RowLocksPanel = lazy(() => import('./RowLocksPanel'));

/** The right with which the server accepts locking and unlocking anyone's lock (`Document.RowLock`, B75). */
export const RowLockPermission = 'Document.RowLock';

/**
 * ✎ B143 (D-538): whether to show «Lock rows…».
 *
 * The decision is the SERVER's: `DocumentSummary.canLockRows` is computed by the same rule as `POST …/row-locks` (a holder of
 * `Document.RowLock` or the document owner with Write on the table; simulation, archive, archiving and a closed period — no).
 * `true` — show (also for an owner without the right, which `/me` does not know); `false` — do not show even to a rights holder:
 * the server would refuse anyway.
 *
 * ⚠ No flag (`undefined`/`null`: the card has not arrived yet, a card without a period, an older server) — the fallback rule
 * from before B143: the `Document.RowLock` right from `/me`.
 */
export function mayLockRows(canLockRows: boolean | null | undefined, me: MeDto | undefined): boolean {
  if (typeof canLockRows === 'boolean') return canLockRows;

  return can(me, RowLockPermission);
}

interface RowLockControlProps {
  readonly documentId: number;
  readonly periodKey: number;
  readonly tableInstanceId: number;
  readonly table: LockTable;
  readonly slice: TableSliceDto;
  /** Locks of this table (current and not yet started). */
  readonly locks: readonly RowLockDto[];
}

/**
 * ✎ B139 (B75): row locking actions in the grid button row.
 *
 * - «Lock rows…» — by the server's `canLockRows` decision in the document card (`mayLockRows`); acts on the selected
 *   rows (a range or the row of the focused cell). Without a selection the button is disabled with a reason (also visible to a screen reader).
 * - «Locked rows: N» — the table's lock list with «Unlock»; only when there are locks.
 */
export function RowLockControl({ documentId, periodKey, tableInstanceId, table, slice, locks }: RowLockControlProps): JSX.Element | null {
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
  const refreshLocks = useRowLocksRefresh(documentId, periodKey);

  if (!allowed && locks.length === 0) return null;

  const picked = pickedRowKeys(slice.rows, range, focus?.rowIndex ?? null);
  const hintId = `row-lock-hint-${String(tableInstanceId)}`;
  const rowName = (rowKey: string): string => rowDisplayName(slice, rowKey);

  return (
    <>
      {allowed && (
        <Button
          variant="default"
          disabled={picked.length === 0}
          {...(picked.length === 0 ? { title: t('rowLock.pickHint'), 'aria-describedby': hintId } : {})}
          onClick={() => {
            if (picked.length > 0) setOpen('lock');
          }}
          data-row-lock-open
        >
          {t('rowLock.lockAction')}
        </Button>
      )}
      {allowed && picked.length === 0 && <VisuallyHidden id={hintId}>{t('rowLock.pickHint')}</VisuallyHidden>}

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
            onClose={() => setOpen(null)}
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

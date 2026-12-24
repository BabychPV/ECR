import type { RowLockDto } from '@/features/documents/rowLocks/api';
import { formatDate } from '@/shared/format/datetime';
import { parseDateOnly } from '@/shared/format/dateOnly';
import { t } from '@/shared/i18n';

/**
 * ✎ B139 (B75, client): pure row-lock logic — no render, so the rules are cheap to verify.
 *
 * ⛔ The client does NOT decide whether a locked row may be edited: the server does (`EditRules`, reason `RowLocked`
 * in `cellPermissions`). Here only display: which row is locked, by whom and until when, and form validation before the request.
 */

/** The table the rows belong to (a table code is unique only within a sheet, F13 D2). */
export interface LockTable {
  readonly sheetCode: string;
  readonly tableCode: string;
  /** Sheet copy; `null` — the original. */
  readonly sheetCopyId: number | null;
}

/** Whether a lock belongs to this table. ⚠ An older response without `sheetCode` — a match by table and copy only. */
export function belongsTo(lock: RowLockDto, table: LockTable): boolean {
  return (
    lock.tableCode === table.tableCode &&
    (lock.sheetCode === undefined || lock.sheetCode === table.sheetCode) &&
    (lock.sheetCopyId ?? null) === table.sheetCopyId
  );
}

/**
 * Current table locks by row key. The server returns only unreleased and unexpired ones, but `isActive = false`
 * occurs for a not-yet-started one (start date in the future) — such a row is still editable, there is no «locked» badge.
 */
export function activeLocksByRow(locks: readonly RowLockDto[] | undefined, table: LockTable): ReadonlyMap<string, RowLockDto> {
  const byRow = new Map<string, RowLockDto>();
  for (const lock of locks ?? []) {
    if (lock.isActive && belongsTo(lock, table)) byRow.set(lock.rowKey, lock);
  }

  return byRow;
}

/** Date `yyyy-MM-dd` for a person — in the interface language; unparsed — as it came. */
export function lockDate(value: string): string {
  const parsed = parseDateOnly(value);

  return parsed === null ? value : formatDate(parsed);
}

/** Who locked: the name from the response, otherwise a neutral «another user» (we do not show the identifier to a person). */
export function lockOwner(lock: RowLockDto): string {
  return lock.ownerDisplayName !== null && lock.ownerDisplayName.trim().length > 0
    ? lock.ownerDisplayName
    : t('rowLock.ownerUnknown');
}

/** Badge explanation: who and until which day (inclusive). */
export function lockHint(lock: RowLockDto): string {
  return t('rowLock.badgeHint', { owner: lockOwner(lock), until: lockDate(lock.lockUntil) });
}

/** Most rows of one lock request (server: `RowLockRules.MaxRowsPerRequest`). */
export const MaxLockRows = 500;

/**
 * Rows the «Lock rows…» action applies to: the selected grid range, otherwise the row of the focused cell.
 * ⚠ The totals row (index outside `rows`) is not included: it is not in the data.
 */
export function pickedRowKeys(
  rows: readonly { readonly rowKey: string }[],
  range: { readonly fromRow: number; readonly toRow: number } | null,
  focusedRow: number | null,
): string[] {
  const from = range?.fromRow ?? focusedRow;
  const to = range?.toRow ?? focusedRow;
  if (from === null || to === null) return [];

  const keys: string[] = [];
  for (let index = Math.max(0, from); index <= Math.min(to, rows.length - 1); index += 1) {
    const row = rows[index];
    if (row !== undefined) keys.push(row.rowKey);
  }

  return keys;
}

import { can, type MeDto } from '@/shared/session/useSession';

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

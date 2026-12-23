import type { CellConflictDto } from '@/api/types';
import type { PendingEdit } from './cellPatchRequest';

// ✎ b51: the conflict model separate from the panel; the panel itself loads lazily (budget of the RowLockDialog dynamic chunk).
/** A version conflict the person has not resolved yet (`B-09`). */
export interface OpenConflict {
  /** Diverging cells as named by the server (`ECR-CELL-0409`). */
  readonly conflicts: readonly CellConflictDto[];

  /** How many divergences the server did not fit in the list (ceiling is 100). */
  readonly more: number;
}

/**
 * "Keep mine": the edits of the conflicting rows on top of the values the person has just been shown.
 *
 * ⛔ The value matters as much as the row version: a cell kept in another month's row is checked by the value
 * (`expected`), and with the old one the server would refuse the person's own decision again.
 */
export function editsOverTheirs(
  edits: Iterable<PendingEdit>,
  conflicts: readonly CellConflictDto[],
): { readonly edits: PendingEdit[]; readonly versions: ReadonlyMap<string, string> } {
  const answered = conflicts.filter(hasCurrentVersion);
  const versions = new Map(answered.map((conflict) => [conflict.rowKey, conflict.currentVersion] as const));
  const theirs = new Map(answered.map((conflict) => [`${conflict.rowKey}:${conflict.columnCode}`, conflict]));

  return {
    versions,
    edits: [...edits]
      .filter((edit) => versions.has(edit.rowKey))
      .map((edit) => {
        const key = `${edit.rowKey}:${edit.columnCode}`;

        const now = theirs.get(key);
        if (now === undefined) return edit;

        // Divided values differ, not the value of the cell: the person has just been shown them.
        return now.theirParts == null
          ? { ...edit, before: now.theirValue ?? null }
          : { ...edit, beforeParts: now.theirParts.map((part) => (part == null ? null : String(part))) };
      }),
  };
}

/**
 * Whether the server named the current row version, i.e. whether there is somewhere to write "Keep mine".
 *
 * ⚠ The check is defensive even though the field is required in the type: the conflict arrives in
 * a `problem+json` extension the compiler does not see (`EcrApiError.conflicts`
 * is `unknown[]`), and an older server or a truncated response without it should
 * disable the button, not bring down the grid.
 */
export function hasCurrentVersion(conflict: CellConflictDto): boolean {
  return typeof conflict.currentVersion === 'string' && conflict.currentVersion.length > 0;
}

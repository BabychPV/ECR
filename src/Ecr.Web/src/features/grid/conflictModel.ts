import type { CellConflictDto } from '@/api/types';

// ✎ b51: the conflict model separate from the panel; the panel itself loads lazily (budget of the RowLockDialog dynamic chunk).
/** A version conflict the person has not resolved yet (`B-09`). */
export interface OpenConflict {
  /** Diverging cells as named by the server (`ECR-CELL-0409`). */
  readonly conflicts: readonly CellConflictDto[];

  /** How many divergences the server did not fit in the list (ceiling is 100). */
  readonly more: number;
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

import { EcrApiError } from '@/api/client';

/** Refusal key «node under closed ancestors» (`POST …/unretire` without `withAncestors`). */
export const ParentRetiredKey = 'err.ECR-REG-0409.parentRetired';

/** Closed ancestors from the `parentRetired` refusal: all closed ones and those of them that are deleted (they cannot be restored together). */
export interface ParentRetired {
  readonly ancestorIds: readonly number[];
  readonly deletedAncestorIds: readonly number[];
}

function ids(value: unknown): number[] {
  return Array.isArray(value) ? value.filter((id): id is number => typeof id === 'number') : [];
}

/**
 * A restore refusal because of closed ancestors, or `null` if the refusal is another.
 *
 * ⚠ A deleted ancestor blocks `withAncestors=true` too (the server restores only closed ones), so «restore together with ancestors»
 * is offered only without deleted ones (`canRestoreWithAncestors`).
 */
export function parentRetiredOf(error: unknown): ParentRetired | null {
  if (!(error instanceof EcrApiError)) return null;
  const extensions = error.problem.extensions2 ?? {};
  if (extensions['messageKey'] !== ParentRetiredKey) return null;

  return { ancestorIds: ids(extensions['ancestorIds']), deletedAncestorIds: ids(extensions['deletedAncestorIds']) };
}

export function canRestoreWithAncestors(refusal: ParentRetired): boolean {
  return refusal.ancestorIds.length > 0 && refusal.deletedAncestorIds.length === 0;
}

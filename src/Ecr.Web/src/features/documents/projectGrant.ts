import type { MeDto } from '@/shared/session/useSession';
import { meetsGrant, type GrantLevelName } from '@/features/workflow/grantLevels';

/*
 * Project grant check — separate from `BusinessKeyChangeAction.tsx` (D-132): administrative pages
 * (`PeriodsPage`, recalculation approval) take only it, while the action module dragged in the whole `SheetActions`.
 * `BusinessKeyChangeAction.tsx` re-exports the function — existing imports do not change.
 */

/**
 * Whether the user has a grant of at least `required` on the project — a mirror of
 * `profile.LevelFor(ResourceKind.Project, id) < required` on the server.
 * A deny wins at any level (FR-6.6).
 */
export function hasProjectGrant(
  me: MeDto | undefined,
  projectId: number,
  required: GrantLevelName,
): boolean {
  if (me === undefined) return false;

  const key = `Project:${String(projectId)}`;
  if ((me.denies ?? []).includes(key)) return false;

  const level = (me.grants ?? {})[key] as GrantLevelName | undefined;
  return level !== undefined && meetsGrant(level, required);
}

/**
 * ✎ P-1129-ACCESS: the same for an action on a SPECIFIC document — a mirror of `AccessProfile.ProjectLevelForDocument`: in owner
 * mode roles apply only in one's own document or with `Document.ViewAll` (`myAccess` of the card — a server decision); for an assignee
 * a project role in someone else's document gives nothing. Legacy — exactly `hasProjectGrant`.
 */
export function hasDocumentGrant(
  me: MeDto | undefined,
  document: { readonly projectId: number; readonly documentAccessMode?: string | null; readonly myAccess?: string | null },
  required: GrantLevelName,
): boolean {
  return roleGrantsApply(document) && hasProjectGrant(me, document.projectId, required);
}

/** Whether the person's role grants apply in this document (per the card). */
export function roleGrantsApply(document: {
  readonly documentAccessMode?: string | null;
  readonly myAccess?: string | null;
}): boolean {
  return document.documentAccessMode !== 'OwnerScoped' || document.myAccess === 'Owner' || document.myAccess === 'ViewAll';
}

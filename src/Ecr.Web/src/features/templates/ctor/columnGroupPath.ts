import type { TemplateHeaderGroupDto } from '@/api/types';
import { localized } from '@/shared/i18n/localized';

/**
 * The group path "Parent › Group" (up to 3 levels) — for the "Group" column of the column table and the dialog labels
 * «Edit selected…».
 *
 * ⚠ A separate module, not an export of `BulkGroupDialog`: the dialog loads lazily (route budget D-132), and
 * a static import of the helper from it would pull the whole dialog into the page chunk.
 */
export function groupPath(groups: readonly TemplateHeaderGroupDto[] | undefined, id: number | null | undefined): string {
  const byId = new Map((groups ?? []).map((group) => [group.id, group] as const));
  const parts: string[] = [];
  let current = id ?? null;

  while (current !== null && parts.length < 3) {
    const group = byId.get(current);
    if (group === undefined) break;
    parts.unshift(localized(group.labelL10n) || group.code);
    current = group.parentId;
  }

  return parts.join(' › ');
}

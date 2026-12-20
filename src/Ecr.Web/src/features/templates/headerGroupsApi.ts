import { apiFetch } from '@/api/client';
import type { GroupRequestItem } from './headerGroupTree';

/** The response of the group tree replacement (`ReplaceHeaderGroupsResponse`). */
export interface ReplaceHeaderGroupsResult {
  readonly presentationRevision: number;
}

/**
 * Replaces the WHOLE tree of column heading groups of a table. A presentation operation: works on a
 * published version too (the `Template.Edit` right), raises `PresentationRevision`.
 */
export function replaceHeaderGroups(
  templateVersionId: number,
  tableId: number,
  groups: readonly GroupRequestItem[],
): Promise<ReplaceHeaderGroupsResult> {
  return apiFetch<ReplaceHeaderGroupsResult>(
    `/api/v1/template-versions/${String(templateVersionId)}/tables/${String(tableId)}/header-groups`,
    {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ groups }),
    },
  );
}

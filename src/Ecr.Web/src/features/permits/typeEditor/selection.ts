import type { PermitType } from '../api/types';
import { findTable, type TypeDraft } from './draftModel';
import { EditorParams, HeadNode } from './editorActions';

/**
 * Selected node of the builder tree: `?t=` (table code or `__head`); missing or unknown — the first
 * table, and when there are no tables yet — the header. One parse for "Structure" and for dialogs (Add column…).
 */
export function selectedNode(params: URLSearchParams, draft: TypeDraft): string {
  const requested = params.get(EditorParams.table);
  return requested === HeadNode || (requested !== null && findTable(draft, requested) !== undefined)
    ? requested
    : (draft.tables[0]?.code ?? HeadNode);
}

/** Code of the selected table for dialogs; `null` — the header is selected. */
export function selectedTableCode(params: URLSearchParams, draft: TypeDraft): string | null {
  const node = selectedNode(params, draft);
  return node === HeadNode ? null : node;
}

/** Server type with the working copy overlaid: what the person sees, not just what is saved. */
export function typeWithDraft(type: PermitType, draft: TypeDraft): PermitType {
  return {
    ...type,
    nameL10n: draft.nameL10n,
    category: draft.category,
    rules: [...draft.rules],
    tables: [...draft.tables],
    headerFields: [...draft.headerFields],
  };
}

import type {
  PreviewScriptRequest,
  ScriptOutlineDto,
  ScriptPreviewRowDto,
  ScriptPreviewTableDto,
} from './types';

/** Ceiling of preview rows on the server. */
export const MaxPreviewRows = 200;
export const DefaultPreviewRows = 50;

export interface PreviewSelection {
  readonly documentId: number | null;
  readonly periodKey: number | null;
  /** `null` means all table instances of the document. */
  readonly tableInstanceId: number | null;
  readonly maxRows?: number;
}

/**
 * Preview request. ⛔ The text is the CURRENT editor text (saved or not),
 * because the person looks at what they just wrote; empty text is not sent, in which case
 * the server takes the saved one.
 *
 * `null` means a preview cannot be requested yet: no document or period chosen.
 */
export function buildPreviewRequest(
  text: string,
  selection: PreviewSelection,
): PreviewScriptRequest | null {
  if (selection.documentId === null || selection.periodKey === null) return null;

  const maxRows = Math.min(
    MaxPreviewRows,
    Math.max(1, Math.trunc(selection.maxRows ?? DefaultPreviewRows)),
  );

  return {
    documentId: selection.documentId,
    periodKey: selection.periodKey,
    maxRows,
    text: text.trim() === '' ? null : text,
    tableInstanceId: selection.tableInstanceId,
  };
}

/** Table instance a preview row belongs to. */
export function tableOfRow(
  tables: readonly ScriptPreviewTableDto[],
  row: ScriptPreviewRowDto,
): ScriptPreviewTableDto | undefined {
  return tables.find((table) => table.rows.includes(row));
}

/** The single template named in the script; `null` if none is named or there are several (documents are then not narrowed). */
export function singleTemplateCode(outline: ScriptOutlineDto | null): string | null {
  const codes = new Set<string>();
  for (const table of outline?.tables ?? []) {
    if (table.templateCode !== null && table.templateCode !== '') codes.add(table.templateCode);
  }
  return codes.size === 1 ? ([...codes][0] ?? null) : null;
}

/** Default period for a document: the first open one, otherwise the first; `null` means no states. */
export function defaultPeriodKey(
  periodStates: readonly { readonly periodKey: number; readonly state: string }[] | null | undefined,
): number | null {
  if (periodStates === undefined || periodStates === null || periodStates.length === 0) return null;

  return (periodStates.find((item) => item.state === 'Open') ?? periodStates[0])?.periodKey ?? null;
}

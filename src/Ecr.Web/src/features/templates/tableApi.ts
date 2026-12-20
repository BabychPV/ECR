import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import type { SaveTableDefRequest, TableDto } from '@/api/types';
import type { TableDraft } from './table';

/** ✎ R3 row-active-condition F2 (AC-1): the body and response of `PUT …/tables/{code}/row-exclusion`. */
export type SaveTableRowExclusionRequest = components['schemas']['SaveTableRowExclusionRequest'];
export type TableRowExclusionStateDto = components['schemas']['TableRowExclusionStateDto'];

/**
 * ✎ R3 F2 (AC-1): the "Rows excluded when" rule of a draft table; `statusColumnCode = null` — remove the rule.
 * A published version refuses with `409` (a change — by a new version).
 */
export function saveTableRowExclusion(
  templateVersionId: number,
  sheetCode: string,
  tableCode: string,
  body: SaveTableRowExclusionRequest,
): Promise<TableRowExclusionStateDto> {
  return apiFetch<TableRowExclusionStateDto>(
    `/api/v1/template-versions/${String(templateVersionId)}/sheets/${encodeURIComponent(sheetCode)}/tables/${encodeURIComponent(tableCode)}/row-exclusion`,
    {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    },
  );
}

/**
 * Calls of the table editor (`W5.1`) — the second vertical slice of template
 * structure authoring via the API, the same pattern as `sheetApi.ts` (W5.0).
 *
 * ⚠ A table is addressed by TWO codes: of the sheet and of the table itself
 * (`/sheets/{sheetCode}/tables/{code}`) — the table code is unique only within
 * its sheet, the same as on the server (`SheetDef.AddTable`).
 */

/**
 * Writes a table; creates it if the code does not exist yet.
 *
 * ⚠ `PUT`, not `POST`: the table address is its **code** within a sheet, and the
 * caller sets it (`D2-147`), like the sheet. Creating and changing are one action.
 */
export function saveTable(
  templateVersionId: number,
  sheetCode: string,
  draft: TableDraft,
): Promise<TableDto> {
  return apiFetch<TableDto>(
    `/api/v1/template-versions/${String(templateVersionId)}/sheets/${encodeURIComponent(sheetCode)}/tables/${encodeURIComponent(draft.code)}`,
    {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(tableBody(draft)),
    },
  );
}

/** Прибирає таблицю з аркуша чернетки (м'яко, `ФВ-7.6`). */
export function deleteTable(
  templateVersionId: number,
  sheetCode: string,
  code: string,
): Promise<void> {
  return apiFetch<void>(
    `/api/v1/template-versions/${String(templateVersionId)}/sheets/${encodeURIComponent(sheetCode)}/tables/${encodeURIComponent(code)}`,
    { method: 'DELETE' },
  );
}

/** Body of the request `PUT …/tables/{code}`. */
function tableBody(draft: TableDraft): SaveTableDefRequest {
  return {
    nameL10n: draft.nameL10n,
    ordinal: draft.ordinal,
    layoutKind: draft.layoutKind,
    rowMode: draft.rowMode,
    maxDynamicRows: draft.maxDynamicRows,
  };
}

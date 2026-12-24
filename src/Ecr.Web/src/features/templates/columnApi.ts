import { apiFetch } from '@/api/client';
import type { SetColumnResultRequest } from '@/api/types';
import type { UsageResponse } from '@/features/registries/api';
import { columnBody, type ColumnDefDto, type ColumnDraft } from './column';
import { styleBody, type StyleDefDto } from './style';

/**
 * Calls of the column editor (`W5.2`) — modelled on `sheetApi.ts` (`FR-2.1`,
 * `W5.0`).
 *
 * ⚠ The table is addressed by a numeric `tableId`, not by a pair of sheet and
 * table codes: the same shape as `SaveTableRelationRequest.SourceTableDefId`/
 * `TargetTableDefId` (`features/tables/api.ts`) — the client already has
 * `TableDto.id` from the previous `GET …/structure`.
 */

/**
 * Writes a column; creates it if the code does not exist yet.
 *
 * ⚠ `PUT`, not `POST` — the same reason as in `saveSheet` (`D2-147`).
 *
 * ⛔ The registry-lookup / cell-style directive, PR B1: when the form carries a style
 * draft (`draft.style !== null`), the style is written FIRST by a separate `PUT
 * …/styles/{code}` — the column needs the just-assigned `StyleDef.Id`, which
 * simply does not exist before this call. Two network actions, not one — the same
 * trade-off already accepted for `ColumnEditor.tsx` A3 (the registry
 * is chosen by a separate request, the column is saved by a separate one): a style and
 * a column are different entities with different CRUD endpoints (`B.0` of the directive), and
 * merging them into one request would mean inventing a contract the server does not
 * declare.
 */
export async function saveColumn(
  templateVersionId: number,
  tableId: number,
  draft: ColumnDraft,
): Promise<ColumnDefDto> {
  const styleId =
    draft.style === null
      ? draft.styleId
      : (
          await apiFetch<StyleDefDto>(
            `/api/v1/template-versions/${String(templateVersionId)}/styles/${encodeURIComponent(draft.style.code)}`,
            {
              method: 'PUT',
              headers: { 'Content-Type': 'application/json' },
              body: JSON.stringify(styleBody(draft.style)),
            },
          )
        ).id;

  const column = await apiFetch<ColumnDefDto>(
    `/api/v1/template-versions/${String(templateVersionId)}/tables/${String(tableId)}/columns/${encodeURIComponent(draft.code)}`,
    {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ ...columnBody(draft), styleId }),
    },
  );

  // After the column: the server takes the month of the saved one. A refusal leaves the form open, and "Save" sends both again.
  if (draft.result !== null) {
    await apiFetch(
      `/api/v1/template-versions/${String(templateVersionId)}/tables/${String(tableId)}/columns/${encodeURIComponent(draft.code)}/result`,
      {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
          result: draft.result.name.trim() === '' ? null : draft.result.name.trim(),
          wholeGroup: draft.result.wholeGroup,
        } satisfies SetColumnResultRequest),
      },
    );
  }

  return column;
}

/**
 * The full column composition — what the `PUT` above accepts (X-02). The edit form
 * opens only from this response: a draft from the poor version structure
 * would erase the extended fields on save.
 */
export function getColumn(templateVersionId: number, tableId: number, code: string): Promise<ColumnDefDto> {
  return apiFetch<ColumnDefDto>(
    `/api/v1/template-versions/${String(templateVersionId)}/tables/${String(tableId)}/columns/${encodeURIComponent(code)}`,
  );
}

/** The {@link getColumn} query key — local, like `columnUsageKey`. */
export function columnKey(
  templateVersionId: number,
  tableId: number,
  code: string,
): readonly ['templates', 'column', number, number, string] {
  return ['templates', 'column', templateVersionId, tableId, code] as const;
}

/** Removes a column from the draft (softly, `FR-7.6`). */
export function deleteColumn(templateVersionId: number, tableId: number, code: string): Promise<void> {
  return apiFetch<void>(
    `/api/v1/template-versions/${String(templateVersionId)}/tables/${String(tableId)}/columns/${encodeURIComponent(code)}`,
    { method: 'DELETE' },
  );
}

/**
 * Where a column is used (FR-8.14): template formulas and methodology
 * bindings that reference it. The `Template.View` right.
 *
 * ⚠ Addressed by the numeric `ColumnDefDto.id`, not by the `tableId`/`code` pair —
 * this is how the server addresses it (`GET /api/v1/column-defs/{id}/usage`).
 */
export function columnUsage(columnDefId: number): Promise<UsageResponse> {
  return apiFetch<UsageResponse>(`/api/v1/column-defs/${String(columnDefId)}/usage`);
}

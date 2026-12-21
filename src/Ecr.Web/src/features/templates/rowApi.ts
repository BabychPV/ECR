import { apiFetch } from '@/api/client';
import { rowBody, type RowDefDto, type RowDraft } from './row';

/**
 * Звернення редактора рядків (`W5.2`) — за зразком `sheetApi.ts` (`ФВ-2.1`,
 * `W5.0`) and `columnApi.ts`.
 *
 * ⚠ A table is addressed by a numeric `tableId` — a row and a column are siblings under
 * the same table, so they are addressed the same way (see the class comment in
 * `Ecr.Application.Templates.SaveRowDefHandler`).
 */

/**
 * Writes a row; creates it if the key does not exist yet.
 *
 * ⚠ `PUT`, not `POST` — the same reason as in `saveSheet`/`saveColumn`
 * (`D2-147`).
 */
export function saveRow(
  templateVersionId: number,
  tableId: number,
  draft: RowDraft,
): Promise<RowDefDto> {
  return apiFetch<RowDefDto>(
    `/api/v1/template-versions/${String(templateVersionId)}/tables/${String(tableId)}/rows/${encodeURIComponent(draft.rowKey)}`,
    {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(rowBody(draft)),
    },
  );
}

/** Прибирає рядок із чернетки (м'яко, `ФВ-7.6`). */
export function deleteRow(templateVersionId: number, tableId: number, rowKey: string): Promise<void> {
  return apiFetch<void>(
    `/api/v1/template-versions/${String(templateVersionId)}/tables/${String(tableId)}/rows/${encodeURIComponent(rowKey)}`,
    { method: 'DELETE' },
  );
}

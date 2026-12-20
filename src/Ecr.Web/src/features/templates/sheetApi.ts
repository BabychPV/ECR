import { apiFetch } from '@/api/client';
import type { SaveSheetDefRequest, SheetDto } from '@/api/types';
import type { SheetDraft } from './sheet';

/**
 * Звернення редактора аркушів (`ФВ-2.1`).
 *
 * ⛔ The first vertical slice of template structure authoring via the API. Before
 * this `SheetDef`/`TableDef`/`ColumnDef` were created only by `Ecr.DataGen`
 * (the test data generator), `RowDef` — only by tests: the template structure
 * could not be created otherwise than by writing an `INSERT` by hand.
 *
 * ⚠ Аркуш адресується версією — так само, як зв'язки між таблицями (`
 * features/tables/api.ts`): правку приймає лише чернетка (`ФВ-7.1`).
 */

/**
 * Writes a sheet; creates it if the code does not exist yet.
 *
 * ⚠ `PUT`, not `POST`: the sheet address is its **code**, and the caller sets it
 * (`D2-147`), as in the relation between tables. Creating and changing are one action.
 */
export function saveSheet(templateVersionId: number, draft: SheetDraft): Promise<SheetDto> {
  return apiFetch<SheetDto>(
    `/api/v1/template-versions/${String(templateVersionId)}/sheets/${encodeURIComponent(draft.code)}`,
    {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(sheetBody(draft)),
    },
  );
}

/** Прибирає аркуш із чернетки (м'яко, `ФВ-7.6`). */
export function deleteSheet(templateVersionId: number, code: string): Promise<void> {
  return apiFetch<void>(
    `/api/v1/template-versions/${String(templateVersionId)}/sheets/${encodeURIComponent(code)}`,
    { method: 'DELETE' },
  );
}

/** Body of the request `PUT …/sheets/{code}`. */
function sheetBody(draft: SheetDraft): SaveSheetDefRequest {
  return {
    isCopyable: draft.isCopyable,
    nameL10n: draft.nameL10n,
    ordinal: draft.ordinal,
    sheetGroup: draft.sheetGroup.trim().length === 0 ? null : draft.sheetGroup.trim(),
    isMandatory: draft.isMandatory,
    isVisible: draft.isVisible,
  };
}

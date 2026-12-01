import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import type { SaveTableDefRequest, TableDto } from '@/api/types';
import type { TableDraft } from './table';

/** ✎ R3 row-active-condition F2 (AC-1): тіло й відповідь `PUT …/tables/{code}/row-exclusion`. */
export type SaveTableRowExclusionRequest = components['schemas']['SaveTableRowExclusionRequest'];
export type TableRowExclusionStateDto = components['schemas']['TableRowExclusionStateDto'];

/**
 * ✎ R3 F2 (AC-1): правило «Rows excluded when» таблиці чернетки; `statusColumnCode = null` — прибрати правило.
 * Опублікована версія відмовляє `409` (зміна — новою версією).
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
 * Звернення редактора таблиць (`W5.1`) — другий вертикальний зріз авторства
 * структури шаблону через API, той самий патерн, що й `sheetApi.ts` (W5.0).
 *
 * ⚠ Таблиця адресується ДВОМА кодами: аркуша й самої таблиці
 * (`/sheets/{sheetCode}/tables/{code}`) — код таблиці унікальний лише в межах
 * свого аркуша, так само, як на сервері (`SheetDef.AddTable`).
 */

/**
 * Записує таблицю; створює її, якщо коду ще немає.
 *
 * ⚠ `PUT`, а не `POST`: адресою таблиці є її **код** у межах аркуша, і задає
 * його викликач (`D2-147`), як і аркуш. Створення й зміна — одна дія.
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

/** Тіло запиту `PUT …/tables/{code}`. */
function tableBody(draft: TableDraft): SaveTableDefRequest {
  return {
    nameL10n: draft.nameL10n,
    ordinal: draft.ordinal,
    layoutKind: draft.layoutKind,
    rowMode: draft.rowMode,
    maxDynamicRows: draft.maxDynamicRows,
  };
}

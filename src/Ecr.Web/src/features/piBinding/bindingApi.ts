import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * Клієнт API прив'язок комірки місячної колонки до PI (`ext.CellSourceBinding`, D-603 крок 3).
 *
 * ⚠ Лише функції й типи, без інтерфейсу: екран прив'язки (`BindingModal`, `WindowEditor`) — окремий крок плану.
 *
 * ⛔ Кожна адреса записана ПОВНІСТЮ одним літералом: сторож `Кожна_дія_сервера_має_споживача_в_інтерфейсі` шукає
 * літерал `/api/v1/…`.
 *
 * ⚠ Межі вікна на рік рахує сервер (`window-preview`) тим самим правилом, що й синк: клієнт логіку не дублює.
 */

/** Прив'язка комірки з кодом і місяцем колонки, тегом, згорткою, вікном і `rowVersion`. */
export type CellBinding = components['schemas']['CellBindingDto'];

/** Вікно комірки: календарний місяць або власні межі (зсув місяця, день, година), кінець виключно. */
export type CellWindow = components['schemas']['CellWindowDto'];

/** Межі вікна для 12 місяців року. */
export type CellWindowPreview = components['schemas']['CellWindowPreviewDto'];

/** Результат прив'язки рядка (або пробного запуску). */
export type CreateCellBindingsResult = components['schemas']['CreateCellBindingsResult'];

/** Прив'язка кількох місячних колонок одного рядка до одного тега (`dryRun` — лише перевірити). */
export type CreateCellBindingsRequest = components['schemas']['CreateCellBindingsCommand'];

/** Зміна згортки, вікна й дозволу ручного значення; `rowVersion` — оптимістичне блокування. */
export type UpdateCellBindingRequest = components['schemas']['UpdateCellBindingCommand'];

/** Запит меж вікна на рік; `tableDefId` — пояс проєкту таблиці. */
export type CellWindowPreviewRequest = components['schemas']['CellWindowPreviewRequest'];

/** ✎ integ-pi-binding-next AC-1: whether the table's cells can be bound (Q-17 cannot) and the server's explanation key. */
export type CellBindingSupport = components['schemas']['CellBindingSupportDto'];

/** Binding support for a table — the server's decision (version layout); the client does not guess it. */
export function fetchCellBindingSupport(tableDefId: number): Promise<CellBindingSupport> {
  return apiFetch<CellBindingSupport>(`/api/v1/tables/${tableDefId}/cell-binding-support`);
}

/** Чинні прив'язки таблиці шаблону. */
export function fetchCellBindings(tableDefId: number): Promise<CellBinding[]> {
  return apiFetch<CellBinding[]>(`/api/v1/tables/${tableDefId}/cell-bindings`);
}

/** Прив'язує колонки рядка (`201`) або показує, що вийшло б (`dryRun`, `200`). */
export function createCellBindings(request: CreateCellBindingsRequest): Promise<CreateCellBindingsResult> {
  return apiFetch<CreateCellBindingsResult>('/api/v1/cell-bindings', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
}

/** Змінює прив'язку. */
export function updateCellBinding(id: number, request: UpdateCellBindingRequest): Promise<CellBinding> {
  return apiFetch<CellBinding>(`/api/v1/cell-bindings/${id}`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
}

/** Знімає прив'язку; значення PI й ручні значення лишаються. */
export function deactivateCellBinding(id: number): Promise<void> {
  return apiFetch<void>(`/api/v1/cell-bindings/${id}`, {
    method: 'DELETE',
  });
}

/** Межі вікна для 12 місяців року (місцевий час і UTC) у поясі проєкту таблиці. */
export function previewCellWindow(request: CellWindowPreviewRequest): Promise<CellWindowPreview> {
  return apiFetch<CellWindowPreview>('/api/v1/cell-bindings/window-preview', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
}

/** ✎ D-603 крок 10: межі «Перевести на прив'язку» (рівно одне), вибрані мапінги й пробний запуск. */
export type ConvertLegacyMapsRequest = components['schemas']['ConvertLegacyMapsCommand'];

/** Підсумок переводу: рядок на мапінг (прив'язка або відмова з ключем каталогу). */
export type ConvertLegacyMapsResult = components['schemas']['ConvertLegacyMapsResult'];

/** Підсумок одного мапінгу поля на комірку. */
export type LegacyMapConversionRow = components['schemas']['FieldMapConversionRowDto'];

/** Переводить мапінги поля на одну комірку на прив'язки (`dryRun` — лише показує, що вийшло б). */
export function convertLegacyMaps(request: ConvertLegacyMapsRequest): Promise<ConvertLegacyMapsResult> {
  return apiFetch<ConvertLegacyMapsResult>('/api/v1/cell-bindings/convert-legacy', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
}

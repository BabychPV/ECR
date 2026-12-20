import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * API client for bindings of a monthly-column cell to PI (`ext.CellSourceBinding`, D-603 step 3).
 *
 * ⚠ Only functions and types, no UI: the binding screen (`BindingModal`, `WindowEditor`) is a separate plan step.
 *
 * ⛔ Each address is written IN FULL as a single literal: the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for
 * the `/api/v1/…` literal.
 *
 * ⚠ Window bounds for the year are computed by the server (`window-preview`) by the same rule as the sync: the client does not duplicate the logic.
 */

/** Cell binding with column code and month, tag, aggregation, window and `rowVersion`. */
export type CellBinding = components['schemas']['CellBindingDto'];

/** Cell window: a calendar month or custom bounds (month shift, day, hour), end exclusive. */
export type CellWindow = components['schemas']['CellWindowDto'];

/** Window bounds for the 12 months of the year. */
export type CellWindowPreview = components['schemas']['CellWindowPreviewDto'];

/** Result of binding a row (or a dry run). */
export type CreateCellBindingsResult = components['schemas']['CreateCellBindingsResult'];

/** Binding several monthly columns of one row to one tag (`dryRun` — check only). */
export type CreateCellBindingsRequest = components['schemas']['CreateCellBindingsCommand'];

/** Change of aggregation, window and manual-value permission; `rowVersion` — optimistic locking. */
export type UpdateCellBindingRequest = components['schemas']['UpdateCellBindingCommand'];

/** Request for window bounds for the year; `tableDefId` — the time zone of the table's project. */
export type CellWindowPreviewRequest = components['schemas']['CellWindowPreviewRequest'];

/** ✎ integ-pi-binding-next AC-1: whether the table's cells can be bound (Q-17 cannot) and the server's explanation key. */
export type CellBindingSupport = components['schemas']['CellBindingSupportDto'];

/** Binding support for a table — the server's decision (version layout); the client does not guess it. */
export function fetchCellBindingSupport(tableDefId: number): Promise<CellBindingSupport> {
  return apiFetch<CellBindingSupport>(`/api/v1/tables/${tableDefId}/cell-binding-support`);
}

/** Current bindings of a template table. */
export function fetchCellBindings(tableDefId: number): Promise<CellBinding[]> {
  return apiFetch<CellBinding[]>(`/api/v1/tables/${tableDefId}/cell-bindings`);
}

/** Binds the row's columns (`201`) or shows what would result (`dryRun`, `200`). */
export function createCellBindings(request: CreateCellBindingsRequest): Promise<CreateCellBindingsResult> {
  return apiFetch<CreateCellBindingsResult>('/api/v1/cell-bindings', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
}

/** Changes a binding. */
export function updateCellBinding(id: number, request: UpdateCellBindingRequest): Promise<CellBinding> {
  return apiFetch<CellBinding>(`/api/v1/cell-bindings/${id}`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
}

/** Removes a binding; PI values and manual values stay. */
export function deactivateCellBinding(id: number): Promise<void> {
  return apiFetch<void>(`/api/v1/cell-bindings/${id}`, {
    method: 'DELETE',
  });
}

/** Window bounds for the 12 months of the year (local time and UTC) in the time zone of the table's project. */
export function previewCellWindow(request: CellWindowPreviewRequest): Promise<CellWindowPreview> {
  return apiFetch<CellWindowPreview>('/api/v1/cell-bindings/window-preview', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
}

/** ✎ D-603 step 10: bounds of «Convert to binding» (exactly one), chosen mappings and a dry run. */
export type ConvertLegacyMapsRequest = components['schemas']['ConvertLegacyMapsCommand'];

/** Conversion summary: a row per mapping (a binding or a refusal with a catalog key). */
export type ConvertLegacyMapsResult = components['schemas']['ConvertLegacyMapsResult'];

/** Summary of one field-to-cell mapping. */
export type LegacyMapConversionRow = components['schemas']['FieldMapConversionRowDto'];

/** Converts mappings of a field to one cell into bindings (`dryRun` — only shows what would result). */
export function convertLegacyMaps(request: ConvertLegacyMapsRequest): Promise<ConvertLegacyMapsResult> {
  return apiFetch<ConvertLegacyMapsResult>('/api/v1/cell-bindings/convert-legacy', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
}

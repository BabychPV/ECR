import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** A column of an RTQP view / table function with a role hint (the "Add PI data" wizard, step 2). */
export type PiObjectColumn = components['schemas']['SourceObjectColumnDto'];
/** Column role in a collection entity (`SourceColumnRole`). */
export type PiColumnRole = components['schemas']['SourceColumnRole'];
export type PiObjectPreviewRequest = components['schemas']['SourceObjectPreviewRequest'];
export type PiObjectPreview = components['schemas']['SourceObjectPreviewDto'];
export type PiElementPaths = components['schemas']['SourceElementPathsDto'];

/** Kind of a catalog object that has columns. */
export type PiObjectKind = 'TemplateView' | 'TableFunction';

/** Cache keys: columns and preview — separately, because the preview reads PI longer than the metadata. */
export const piObjectKeys = {
  columns: (dataSourceId: number, kind: PiObjectKind, name: string) =>
    ['data-sources', dataSourceId, 'objects', 'columns', kind, name] as const,
  preview: (dataSourceId: number, request: PiObjectPreviewRequest) =>
    ['data-sources', dataSourceId, 'objects', 'preview', request] as const,
  elementPaths: (dataSourceId: number, elementId: string) =>
    ['data-sources', dataSourceId, 'objects', 'element-paths', elementId] as const,
};

/*
 * ✎ integ-pi-source-wizard (lane 1): the contract for the wizard's client lane (screens 2–3 of layout 11.12).
 * ⛔ Addresses are written out in full — the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for the literal `/api/v1/…`
 * with the method next to it (the same technique as `sourceEntityApi.ts`).
 */

/**
 * Columns of a view `[Master].[Category].[…]` or a table function with types and suggested roles
 * (ID → Key, StartTime → Start, Modified → ChangedAt). A view is absent in PI — `422` (`viewMissing`); PI is silent — `503`.
 */
export function fetchPiObjectColumns(dataSourceId: number, kind: PiObjectKind, name: string): Promise<PiObjectColumn[]> {
  const query = new URLSearchParams({ kind, name });
  return apiFetch<PiObjectColumn[]>(`/api/v1/data-sources/${dataSourceId}/objects/columns?${query.toString()}`);
}

/**
 * The first rows of a view (newest first) or of a custom RTQP query (only one `SELECT`, bounds — `@PeriodStart`/`@PeriodEnd`).
 * Stores nothing.
 */
export function previewPiObject(dataSourceId: number, request: PiObjectPreviewRequest): Promise<PiObjectPreview> {
  return apiFetch<PiObjectPreview>(`/api/v1/data-sources/${dataSourceId}/objects/preview`, {
    method: 'POST',
    body: JSON.stringify(request),
  });
}

/**
 * ✎ all1217-pi-data-flow: full AF hierarchy paths of an element (element names repeat — the path tells them apart). One
 * PI call per chosen element.
 */
export function fetchPiElementPaths(dataSourceId: number, elementId: string): Promise<PiElementPaths> {
  const query = new URLSearchParams({ elementId });
  return apiFetch<PiElementPaths>(`/api/v1/data-sources/${dataSourceId}/objects/element-paths?${query.toString()}`);
}

import { apiFetch, apiFetchResponse } from '@/api/client';
import type { components } from '@/api/schema';
import { fileNameOf } from '@/shared/download/fileName';

/*
 * D-463 «PI data» and «Where this value comes from» — a client for
 * `GET /api/v1/sources/{id}/raw-data/*` (Integration.View | Integration.Manage) and
 * `GET /api/v1/documents/{id}/tables/{instanceId}/cell-source*` (Document.View, exactly access to the cell).
 *
 * ⚠ Only what has already been collected (`ext.RawDataPoint`): no live request to PI is made here.
 * ⚠ The server returns `decimal` as a STRING (precision beyond double); for the chart numbers go through `Number()`,
 * into the table — as is.
 */
export type RawDataTagsView = components['schemas']['RawDataTagsView'];
export type RawDataTag = components['schemas']['RawDataTag'];
export type RawPointView = components['schemas']['RawPointView'];
export type RawPointPage = components['schemas']['PagedResultOfRawPointView'];
export type RawSeriesView = components['schemas']['RawSeriesView'];
export type RawSeriesBucket = components['schemas']['RawSeriesBucket'];
export type RawCoverageView = components['schemas']['RawCoverageView'];
export type RawInterval = components['schemas']['RawInterval'];
export type RawCollectionStatus = components['schemas']['RawCollectionStatus'];
export type CellSourceView = components['schemas']['CellSourceView'];
export type CellSourceItem = components['schemas']['CellSourceItem'];
export type CellSourceEvent = components['schemas']['CellSourceEvent'];
export type CellFoldView = components['schemas']['CellFoldView'];
export type CellBindingView = components['schemas']['CellBindingView'];
type CoverageEventPage = components['schemas']['PagedResultOfCoverageEventView'];

/** Points table page size. */
export const PointsPageSize = 100;

/** Chart buckets: a ~1000 px width gives ≤ 2 px per bucket — the eye does not tell denser apart. */
export const ChartBuckets = 500;

/** Request window in UTC (ISO). */
export interface RawWindow {
  readonly fromUtc: string;
  readonly toUtc: string;
}

/** Administrative view series. */
export interface RawSeriesRef extends RawWindow {
  readonly entityId: number;
  readonly path: string;
}

/** Document cell. */
export interface CellRef {
  readonly documentId: number;
  readonly tableInstanceId: number;
  readonly rowKey: string;
  readonly columnDefId: number;
}

function seriesQuery(ref: RawSeriesRef, extra: Record<string, string | null> = {}): string {
  const query = new URLSearchParams({ path: ref.path, fromUtc: ref.fromUtc, toUtc: ref.toUtc });
  for (const [key, value] of Object.entries(extra)) {
    if (value !== null && value.length > 0) query.set(key, value);
  }

  return query.toString();
}

/** Entity and its tags. */
export function fetchRawTags(entityId: number): Promise<RawDataTagsView> {
  return apiFetch<RawDataTagsView>(`/api/v1/sources/${String(entityId)}/raw-data/tags`);
}

/** Page of tag points, newest first. */
export function fetchRawPoints(ref: RawSeriesRef, cursor: string | null): Promise<RawPointPage> {
  const query = seriesQuery(ref, { cursor, limit: String(PointsPageSize) });

  return apiFetch<RawPointPage>(`/api/v1/sources/${String(ref.entityId)}/raw-data/points?${query}`);
}

/** Aggregated series for the chart. */
export function fetchRawSeries(ref: RawSeriesRef): Promise<RawSeriesView> {
  const query = seriesQuery(ref, { buckets: String(ChartBuckets) });

  return apiFetch<RawSeriesView>(`/api/v1/sources/${String(ref.entityId)}/raw-data/series?${query}`);
}

/** Window coverage by collection and the state of the last run. */
export function fetchRawCoverage(entityId: number, window: RawWindow): Promise<RawCoverageView> {
  const query = new URLSearchParams({ fromUtc: window.fromUtc, toUtc: window.toUtc });

  return apiFetch<RawCoverageView>(`/api/v1/sources/${String(entityId)}/raw-data/coverage?${query.toString()}`);
}

/** Coverage journal events of an entity (why collected data did not land in documents), newest first. */
export function fetchEntityCoverageEvents(
  entityId: number,
  cursor: string | null,
  periodKey: number | null = null,
): Promise<CoverageEventPage> {
  const query = new URLSearchParams({ entity: String(entityId), limit: '50' });
  if (cursor !== null) query.set('cursor', cursor);
  if (periodKey !== null) query.set('periodKey', String(periodKey));

  return apiFetch<CoverageEventPage>(`/api/v1/collection-runs/coverage-events?${query.toString()}`);
}

/** Downloaded CSV. */
export interface RawExportFile {
  readonly blob: Blob;
  readonly fileName: string | null;
}

/**
 * CSV of tag points.
 *
 * ⛔ `fetch` → blob, not a link: with a link the browser would show a refusal (`422` above the ceiling, `403`) as raw JSON.
 * ⚠ `method: 'GET'` explicitly — the guard `EndpointCoverageTests` derives the method from the function name.
 */
export async function fetchRawExport(ref: RawSeriesRef): Promise<RawExportFile> {
  const query = seriesQuery(ref);
  const response = await apiFetchResponse(`/api/v1/sources/${String(ref.entityId)}/raw-data/export.csv?${query}`, {
    method: 'GET',
  });

  return { blob: await response.blob(), fileName: fileNameOf(response.headers.get('Content-Disposition')) };
}

function cellQuery(cell: CellRef, extra: Record<string, string | null> = {}): string {
  const query = new URLSearchParams({ rowKey: cell.rowKey, columnDefId: String(cell.columnDefId) });
  for (const [key, value] of Object.entries(extra)) {
    if (value !== null && value.length > 0) query.set(key, value);
  }

  return query.toString();
}

/** Where a cell gets its PI value from. */
export function fetchCellSource(cell: CellRef): Promise<CellSourceView> {
  const { documentId, tableInstanceId } = cell;

  return apiFetch<CellSourceView>(
    `/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/cell-source?${cellQuery(cell)}`,
  );
}

/**
 * ✎ D-603: a points range different from the cell window (`from`/`to`, UTC). The server accepts it only with
 * `Integration.View`/`Integration.Manage`; without the right — `404`, so a client without the right does not send it.
 */
function rangeParams(range: RawWindow | null): Record<string, string | null> {
  return range === null ? {} : { from: range.fromUtc, to: range.toUtc };
}

/** Raw points of the mapping tag for the cell period (or for a range — with the integration right). */
export function fetchCellPoints(
  cell: CellRef,
  mapId: number,
  cursor: string | null,
  range: RawWindow | null = null,
): Promise<RawPointPage> {
  const { documentId, tableInstanceId } = cell;
  const query = cellQuery(cell, { mapId: String(mapId), cursor, limit: String(PointsPageSize), ...rangeParams(range) });

  return apiFetch<RawPointPage>(
    `/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/cell-source/points?${query}`,
  );
}

/** Aggregated series of the mapping tag for the cell period (or for a range — with the integration right). */
export function fetchCellSeries(cell: CellRef, mapId: number, range: RawWindow | null = null): Promise<RawSeriesView> {
  const { documentId, tableInstanceId } = cell;
  const query = cellQuery(cell, { mapId: String(mapId), buckets: String(ChartBuckets), ...rangeParams(range) });

  return apiFetch<RawSeriesView>(
    `/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}/cell-source/series?${query}`,
  );
}

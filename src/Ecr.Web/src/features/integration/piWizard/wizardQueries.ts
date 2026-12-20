import { fetchSourceCatalog } from '@/features/mapping/piafCatalogApi';
import { fetchEventTemplates, probeSourceEvents } from '@/features/sources/sourceEventsApi';
import { fetchPiElementPaths, fetchPiObjectColumns, piObjectKeys, previewPiObject, type PiObjectPreviewRequest } from '../piObjectsApi';

/*
 * Wizard queries: steps 1 and 2 read the same keys, so the preview and columns read in step 1 are taken by step 2 from the cache.
 * ⚠ `retry: false`: PI is an interactive choice; a source 503 is shown at once with "retry", not after ~20 s of retries.
 */

/** The first 5 rows of a view (newest first). */
export function viewPreviewRequest(view: string): PiObjectPreviewRequest {
  return { view, sql: null, rows: 5, fromUtc: null, toUtc: null };
}

/** The first 5 rows of a custom query (the window — the last 31 days, as on the server by default). */
export function sqlPreviewRequest(sql: string): PiObjectPreviewRequest {
  return { view: null, sql, rows: 5, fromUtc: null, toUtc: null };
}

export function previewQuery(dataSourceId: number, request: PiObjectPreviewRequest) {
  return {
    queryKey: piObjectKeys.preview(dataSourceId, request),
    queryFn: () => previewPiObject(dataSourceId, request),
    retry: false,
    staleTime: 60_000,
  } as const;
}

export function viewColumnsQuery(dataSourceId: number, view: string) {
  return {
    queryKey: piObjectKeys.columns(dataSourceId, 'TemplateView', view),
    queryFn: () => fetchPiObjectColumns(dataSourceId, 'TemplateView', view),
    retry: false,
    staleTime: 300_000,
  } as const;
}

export function eventTemplatesQuery(dataSourceId: number) {
  return {
    queryKey: ['data-sources', dataSourceId, 'event-templates'] as const,
    queryFn: () => fetchEventTemplates(dataSourceId),
    retry: false,
    staleTime: 300_000,
  } as const;
}

/** The 5 latest events of a template. */
export function latestEventsQuery(dataSourceId: number, template: string) {
  return {
    queryKey: ['data-sources', dataSourceId, 'probe-events', template, 5] as const,
    queryFn: () => probeSourceEvents(dataSourceId, { template, maxEvents: 5 }),
    retry: false,
    staleTime: 60_000,
  } as const;
}

/** Attributes of an element template — a catalog node `?template=<name>`. */
export function templateNodeQuery(dataSourceId: number, template: string) {
  const path = `?template=${template}`;

  return {
    queryKey: ['piaf-catalog', dataSourceId, path, '', null] as const,
    queryFn: () => fetchSourceCatalog(dataSourceId, { path, search: '', cursor: null }),
    retry: false,
    staleTime: 300_000,
  } as const;
}

/** How many template attributes the check on real values shows (the server accepts up to 20). */
export const TemplatePreviewAttributes = 6;

/**
 * ✎ all1217-pi-data-flow: current values of element template attributes — by the same template query by which
 * collection will read. The chosen attribute — first; the chosen element — only its row.
 */
export function templatePreviewRequest(
  template: string,
  attributes: readonly string[],
  elementId: string | null,
): PiObjectPreviewRequest {
  return { view: null, sql: null, rows: 5, fromUtc: null, toUtc: null, template, attributes: [...attributes], elementId };
}

/** AF hierarchy paths of the chosen element. */
export function elementPathsQuery(dataSourceId: number, elementId: string) {
  return {
    queryKey: piObjectKeys.elementPaths(dataSourceId, elementId),
    queryFn: () => fetchPiElementPaths(dataSourceId, elementId),
    retry: false,
    staleTime: 300_000,
  } as const;
}

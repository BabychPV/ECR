import { apiFetch, apiFetchResponse } from '@/api/client';
import type { components } from '@/api/schema';
import { fileNameOf } from '@/shared/download/fileName';
import { formatDateTime } from '@/shared/format';
import type { RawExportFile, RawWindow } from './api';

/*
 * D-465 «PI data» for PI events (Event Frames) — a client for `GET /api/v1/sources/{id}/raw-data/events*`
 * (Integration.View | Integration.Manage).
 *
 * ⚠ Storage only: attribute values are the last sync read, no live request to PI is made.
 * ⚠ A document the person does not see is returned by the server without the row key, document and cell values.
 */
export type PiEventMapsView = components['schemas']['PiEventMapsView'];
export type PiEventMapView = components['schemas']['PiEventMapView'];
export type PiEventView = components['schemas']['PiEventView'];
export type PiEventAttributeView = components['schemas']['PiEventAttributeView'];
export type PiEventRemovalsView = components['schemas']['PiEventRemovalsView'];
export type PiEventRemovalView = components['schemas']['PiEventRemovalView'];
export type CellEventSourceItem = components['schemas']['CellEventSourceItem'];
export type SourceEventLinkStatus = components['schemas']['SourceEventLinkStatus'];
type PiEventPage = components['schemas']['PagedResultOfPiEventView'];

/** Events page size (each carries attributes). */
export const EventsPageSize = 50;

/** Event list filters. */
export interface PiEventFilters {
  readonly mapId: number | null;
  readonly statuses: readonly SourceEventLinkStatus[];
  readonly element: string;
  readonly name: string;
}

/** Request for the entity's events for the window. */
export interface PiEventsRef extends RawWindow {
  readonly entityId: number;
  readonly filters: PiEventFilters;
}

/** Request string: window + filters (empty ones are not sent). */
export function eventsQuery(ref: PiEventsRef, extra: Record<string, string | null> = {}): string {
  const query = new URLSearchParams({ fromUtc: ref.fromUtc, toUtc: ref.toUtc });
  const { mapId, statuses, element, name } = ref.filters;
  if (mapId !== null) query.set('mapId', String(mapId));
  for (const status of statuses) query.append('status', status);
  if (element.trim().length > 0) query.set('element', element.trim());
  if (name.trim().length > 0) query.set('name', name.trim());
  for (const [key, value] of Object.entries(extra)) {
    if (value !== null && value.length > 0) query.set(key, value);
  }

  return query.toString();
}

/** Event mappings of the entity and periods that cross the window. */
export function fetchPiEventMaps(entityId: number, window: RawWindow): Promise<PiEventMapsView> {
  const query = new URLSearchParams({
    fromUtc: window.fromUtc,
    toUtc: window.toUtc,
  });

  return apiFetch<PiEventMapsView>(`/api/v1/sources/${String(entityId)}/raw-data/events/maps?${query.toString()}`);
}

/** Key of the entity event matches by window: both the «Events» panel and the entity page read with one cache (the tab only when present). */
export const piEventMapsKey = (entityId: number, window: RawWindow) =>
  ['piData', 'eventMaps', entityId, window.fromUtc, window.toUtc] as const;

/** Events page, newest first. */
export function fetchPiEvents(ref: PiEventsRef, cursor: string | null): Promise<PiEventPage> {
  const query = eventsQuery(ref, { cursor, limit: String(EventsPageSize) });

  return apiFetch<PiEventPage>(`/api/v1/sources/${String(ref.entityId)}/raw-data/events?${query}`);
}

/** Deletion journal of event rows for the window. */
export function fetchPiEventRemovals(entityId: number, window: RawWindow): Promise<PiEventRemovalsView> {
  const query = new URLSearchParams({
    fromUtc: window.fromUtc,
    toUtc: window.toUtc,
  });

  return apiFetch<PiEventRemovalsView>(
    `/api/v1/sources/${String(entityId)}/raw-data/events/removed?${query.toString()}`,
  );
}

/**
 * CSV of events × fields.
 *
 * ⛔ `fetch` → blob: with a link the browser would show a refusal (`422` above the ceiling) as raw JSON.
 * ⚠ `method: 'GET'` explicitly — the guard `EndpointCoverageTests` derives the method from the function name.
 */
export async function fetchPiEventExport(ref: PiEventsRef): Promise<RawExportFile> {
  const response = await apiFetchResponse(
    `/api/v1/sources/${String(ref.entityId)}/raw-data/events/export.csv?${eventsQuery(ref)}`,
    { method: 'GET' },
  );

  return {
    blob: await response.blob(),
    fileName: fileNameOf(response.headers.get('Content-Disposition')),
  };
}

/**
 * Moment in the project time zone (`timeZoneId`), in the interface language; a zone unknown to the browser — the server's raw local string.
 */
export function formatProjectTime(utc: string | null, timeZoneId: string, local: string | null): string {
  if (utc === null) return '';

  try {
    return formatDateTime(utc, {
      dateStyle: 'medium',
      timeStyle: 'medium',
      timeZone: timeZoneId,
    });
  } catch {
    return local ?? utc;
  }
}

/** The same moment in UTC — as visible text and in the tooltip. */
export function formatUtcMoment(utc: string | null): string {
  return utc === null
    ? ''
    : `${formatDateTime(utc, { dateStyle: 'medium', timeStyle: 'medium', timeZone: 'UTC' })} UTC`;
}

/** PI value for display: a number verbatim, otherwise text. */
export function piValueText(attribute: PiEventAttributeView): string {
  // ⚠ The server returns decimal(34,16) as a string with trailing zeros — shown without them (as in the raw points D-463).
  if (attribute.piValueNumeric !== null) return trimDecimal(attribute.piValueNumeric);
  return attribute.piValueText ?? '—';
}

/** Decimal number verbatim, without trailing zeros after the point. */
export function trimDecimal(value: string): string {
  return value.includes('.') ? value.replace(/0+$/, '').replace(/\.$/, '') : value;
}

import { apiFetch, apiFetchResponse } from '@/api/client';
import type { components } from '@/api/schema';
import { fileNameOf } from '@/shared/download/fileName';

/** A registry row with field values (`GET …/rows`, RT-13). */
export type RegistryRow = components['schemas']['RegistryRowDto'];

/** A row field value: `value` as a string (a number — without losing digits), `display`, `unit`. */
export type RegistryRowValue = components['schemas']['RegistryRowValueDto'];

/** A page of rows: `items`, `nextCursor` (`null` — end), `totalCount`. */
export type RegistryRowsPage = components['schemas']['PagedResultOfRegistryRowDto'];

/** A batch of row changes (`POST …/entries/batch`, RT-14). */
export type RegistryBatchRequest = components['schemas']['RegistryBatchRequest'];

/** A batch row: `clientRowId`, `op` (`upsert`/`delete`), `id?`, `code?`, `baseVersion?`, `values`. */
export type RegistryBatchItem = components['schemas']['RegistryBatchItemDto'];

/** Batch report: `applied`, `dryRun`, counters, `rows[]` in batch order. */
export type RegistryBatchResult = components['schemas']['RegistryBatchResult'];

/** Parameters for reading registry rows. */
export interface RegistryRowsQuery {
  /** Business effective date `yyyy-MM-dd`; required for a temporal registry. */
  readonly asOf?: string;
  /** System moment ISO UTC — the "as of" value (history); without it — current. */
  readonly asOfUtc?: string;
  /** Composition parent (for a part) or cascade. */
  readonly parentEntryId?: number;
  /** Only these entries (≤ 500); the visibility rule at `asOf` applies here too. */
  readonly ids?: readonly number[];
  /** Substring of the code, name or text field. */
  readonly q?: string;
  /** Field code → exact value in the `value` representation. */
  readonly fields?: Readonly<Record<string, string>>;
  /** Cursor from the previous page. */
  readonly cursor?: string | null;
  /** Page size, 1…500 (the server rejects more, rather than truncating). */
  readonly limit?: number;
}

/** Default page size. */
export const REGISTRY_ROWS_PAGE = 100;

/** Query string: empty parameters are not sent, field filters — `field.<CODE>`. */
export function registryRowsQuery(query: RegistryRowsQuery): string {
  const params = new URLSearchParams();

  if (query.asOf) params.set('asOf', query.asOf);
  if (query.asOfUtc) params.set('asOfUtc', query.asOfUtc);
  if (query.parentEntryId !== undefined) params.set('parentEntryId', String(query.parentEntryId));
  for (const id of query.ids ?? []) params.append('id', String(id));
  if (query.q?.trim()) params.set('q', query.q.trim());

  for (const [field, value] of Object.entries(query.fields ?? {})) {
    // A cleared filter field means "no filter", not "an empty value".
    if (value.trim()) params.set(`field.${field}`, value.trim());
  }

  if (query.cursor) params.set('cursor', query.cursor);
  params.set('limit', String(query.limit ?? REGISTRY_ROWS_PAGE));

  return params.toString();
}

/**
 * A page of registry rows with values (FEATURE-REGISTRY-TABLES §7.1). Consumer — the data editor
 * grid (RT-30).
 *
 * ⛔ A row's `version` is an opaque token: it is returned as `baseVersion` in the batch (RT-14), not
 * parsed. Numbers arrive as strings and stay so — `Number(...)` would cut digits.
 */
export function getRegistryRows(code: string, query: RegistryRowsQuery = {}): Promise<RegistryRowsPage> {
  return apiFetch<RegistryRowsPage>(
    `/api/v1/registries/${encodeURIComponent(code)}/rows?${registryRowsQuery(query)}`,
  );
}

/**
 * Batch write of registry rows (FEATURE-REGISTRY-TABLES §7.1, RT-14). Consumer — the data editor
 * grid (RT-31): the live check (`dryRun`) and `Ctrl+S`.
 *
 * ⛔ The response is always a report (200): row errors (`entryChanged`, `keyTaken`, values) lie in
 * `rows[].errors`, not in a refusal. `applied: false` means NOTHING was written.
 */
export function saveBatch(
  code: string,
  items: readonly RegistryBatchItem[],
  dryRun: boolean,
): Promise<RegistryBatchResult> {
  return apiFetch<RegistryBatchResult>(
    `/api/v1/registries/${encodeURIComponent(code)}/entries/batch?dryRun=${dryRun ? 'true' : 'false'}`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ items: [...items] } satisfies RegistryBatchRequest),
    },
  );
}

/** A record history row (`GET …/entries/{id}/history`, RT-15). */
export type RegistryEntryHistoryItem = components['schemas']['RegistryEntryHistoryItemDto'];

/** History page: newest first, `nextCursor` (`null` — end), `totalCount`. */
export type RegistryEntryHistoryPage = components['schemas']['PagedResultOfRegistryEntryHistoryItemDto'];

/**
 * Registry entry history: who changed what and when (FEATURE-REGISTRY-TABLES §8.5, RT-15). Consumer —
 * the "History" tab of the record drawer (RT-33).
 *
 * ⚠ `kind` — `created`, `value`, `name`, `validity`, `active`, `deleted`; the value is a string, in the
 * `GET …/rows` representation (`Lookup` — Id, the target name — in `oldDisplay`/`newDisplay`).
 */
export function getRegistryEntryHistory(
  code: string,
  entryId: number,
  page: { readonly cursor?: string | null; readonly limit?: number } = {},
): Promise<RegistryEntryHistoryPage> {
  const params = new URLSearchParams();
  if (page.cursor) params.set('cursor', page.cursor);
  params.set('limit', String(page.limit ?? 50));

  return apiFetch<RegistryEntryHistoryPage>(
    `/api/v1/registries/${encodeURIComponent(code)}/entries/${entryId}/history?${params.toString()}`,
  );
}

/** Registry export format. */
export type RegistryExportFormat = 'csv' | 'xlsx';

/** The downloaded export file: the body and the name the server suggested (or `null`). */
export interface RegistryExportFile {
  readonly blob: Blob;
  readonly fileName: string | null;
}

/**
 * Export of registry entries valid at `asOf` (RT-16): CSV (import accepts it back) or XLSX. References —
 * by codes. Consumer — the export menu of the data editor (RT-33).
 *
 * `includeChildren` adds the composition parts (FR-8.16), recursively: CSV comes as a ZIP archive
 * (`01-PARENT.csv`, `02-PART.csv`… — the number sets the import order), XLSX — a sheet per registry.
 *
 * ⛔ `fetch` → blob, not a link: with a link the browser would show the refusal (`422`, `403`) as raw JSON.
 *
 * ⚠ `method: 'GET'` is named explicitly: the guard `EndpointCoverageTests` derives the method from the function name, and
 * `apiFetchResponse` is not in its list.
 */
export async function fetchRegistryExport(
  code: string,
  format: RegistryExportFormat,
  asOf?: string,
  includeChildren = false,
): Promise<RegistryExportFile> {
  const params = new URLSearchParams({ format });
  if (asOf) params.set('asOf', asOf);
  if (includeChildren) params.set('includeChildren', 'true');

  const response = await apiFetchResponse(
    `/api/v1/registries/${encodeURIComponent(code)}/export?${params.toString()}`,
    { method: 'GET' },
  );

  return {
    blob: await response.blob(),
    fileName: fileNameOf(response.headers.get('Content-Disposition')),
  };
}

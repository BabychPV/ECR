import { apiFetch, EcrApiError } from '@/api/client';
import { fetchAllPages, type CursorPage } from '@/api/fetchAllPages';
import type {
  DocumentSummary,
  DocumentTableDto,
  RegistryDefDto,
  RegistryEntryDto,
  CompactTableSliceDto,
  TableSliceDto,
  UnitRef,
} from '@/api/types';
import type { MapColumn } from './sourceEventMapForm';

/**
 * Auxiliary reads of the "PI events" tab and the event mapping form: documents, the document's dynamic tables, their
 * columns, units and reference records, all via existing endpoints, without a new contract.
 *
 * ⚠ Cache keys are our own, with the `source-events` prefix, not from `queryKeys.ts` (a shared file, changes to it go
 * through a warning). The unit and reference keys match the rest of the client by request shape but not by name:
 * a double read here is cheaper than editing the shared file.
 */
export const SourceEventsKeys = {
  all: ['source-events'] as const,
  events: (sourceEntityId: number, filters: unknown) => ['source-events', 'events', sourceEntityId, filters] as const,
  /** Prefix of all pages and filters of an entity's events, for invalidation after sync and mapping edit. */
  eventsOf: (sourceEntityId: number) => ['source-events', 'events', sourceEntityId] as const,
  maps: (sourceEntityId: number) =>['source-events', 'maps', sourceEntityId] as const,
  /** Prefix of all row-window binding lists, for invalidation after save, pause, delete. */
  rowWindowMapsAll: ['source-events', 'row-window-maps'] as const,
  rowWindowMaps: (sourceEntityId: number) => ['source-events', 'row-window-maps', sourceEntityId] as const,
  templates: (dataSourceId: number) => ['source-events', 'templates', dataSourceId] as const,
  documents: ['source-events', 'documents'] as const,
  tables: (documentId: number) => ['source-events', 'tables', documentId] as const,
  columns: (documentId: number, tableInstanceId: number) => ['source-events', 'columns', documentId, tableInstanceId] as const,
  units: ['source-events', 'units'] as const,
  registries: ['source-events', 'registries'] as const,
  entries: (code: string) => ['source-events', 'entries', code] as const,
};

/**
 * Documents the user sees: ALL pages (PSS-19c): an event mapping is bound to a site document, and
 * a binding to a document beyond the first page (500) stayed without a name and without a choice.
 */
export function fetchDocuments({ signal }: { signal?: AbortSignal } = {}): Promise<CursorPage<DocumentSummary>> {
  // ⚠ A page (`items` + `nextCursor`), not an array: the tab says "showing the first N" if the safety limit fired.
  return fetchAllPages<DocumentSummary>('/api/v1/documents', { signal });
}

/**
 * Dynamic document tables, one per table definition (events go into the definition, and an instance
 * is needed only to read the columns).
 */
export async function fetchDynamicTables(documentId: number): Promise<DocumentTableDto[]> {
  const tables = await apiFetch<DocumentTableDto[]>(`/api/v1/documents/${documentId}/tables`);
  const seen = new Set<number>();

  return tables.filter((table) => {
    if (!table.allowsDynamicRows || seen.has(table.tableDefId)) return false;
    seen.add(table.tableDefId);
    return true;
  });
}

/**
 * Columns of a table from one of its instances (`ColumnDto` carries the type, reference and unit of the column).
 * ✎ Paging (DESIGN-doc-server-paging §6): the frame alone (`compact?rows=0`) - columns without a single row, not the whole slice
 * (HSE401: 6 430 rows read to learn 62 columns).
 */
export async function fetchTableColumns(documentId: number, tableInstanceId: number): Promise<MapColumn[]> {
  const body = await apiFetch<CompactTableSliceDto | TableSliceDto>(`/api/v1/documents/${documentId}/tables/${tableInstanceId}/compact?rows=0`);
  const columns = 'slice' in body ? body.slice.columns : body.columns;

  return columns.map((column) => ({
    id: column.id,
    code: column.code,
    header: column.header,
    dataType: column.dataType,
    lookupRegistryDefId: column.lookupRegistryDefId,
    unitId: column.unitId,
  }));
}

export function fetchUnits(): Promise<UnitRef[]> {
  return apiFetch<UnitRef[]>('/api/v1/units');
}

export function fetchRegistries(): Promise<RegistryDefDto[]> {
  return apiFetch<RegistryDefDto[]>('/api/v1/registries');
}

export function fetchRegistryEntries(code: string): Promise<RegistryEntryDto[]> {
  return apiFetch<RegistryEntryDto[]>(`/api/v1/registries/${encodeURIComponent(code)}/entries`);
}

/** Document URL for the needed period: the same form as in the document list. */
export function documentHref(documentId: number, periodKey: number | null): string {
  return `/documents/${documentId}` + (periodKey === null ? '' : `?periodKey=${periodKey}`);
}

/**
 * The template catalog is not configured on the environment: a state, not an empty list (§4.7.2): `422 ECR-INT-0422`
 * (`eventQueryNotConfigured`, `queryKindNotConfigured`, `queryKindNotSupported`).
 */
export function isEventsNotConfigured(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.status === 422 && error.problem.errorCode === 'ECR-INT-0422';
}

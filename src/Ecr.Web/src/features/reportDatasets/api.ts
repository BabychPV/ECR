import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch, apiFetchResponse } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import { sourceRefOf } from './draftModel';
import type { DatasetGasLevel } from './sourceBase';
import type {
  DatasetCalcSubject,
  DatasetJoinKind,
  DatasetJoinSpec,
  DatasetSourceSchema,
  DatasetSourceShape,
  DatasetSourceSpec,
  DatasetSpec,
  SourceRef,
} from './draftModel';

/** A row of the report datasets list. */
export type ReportDatasetListItem = components['schemas']['ReportDatasetListItem'];

/**
 * The report datasets list (`GET /api/v1/report-datasets`, right `ReportDataset.View`). Archived datasets all come
 * (`includeArchived`): the page hides them behind the «archived» filter, not a separate request.
 */
export function listReportDatasets(): Promise<ReportDatasetListItem[]> {
  return apiFetch<ReportDatasetListItem[]>('/api/v1/report-datasets?includeArchived=true');
}

export type ReportDatasetArchived = components['schemas']['ReportDatasetArchivedDto'];

/** Deletes a dataset that was never published (`DELETE`, right `ReportDataset.Edit`). A published one — 409. */
export function deleteReportDataset(datasetId: number): Promise<void> {
  return apiFetch<void>(`/api/v1/report-datasets/${String(datasetId)}`, { method: 'DELETE' });
}

/**
 * Archives a published dataset: the view disappears, revisions remain. 409 `inUse` — the view is read by other database objects, in
 * the `dependants` extension is their list.
 */
export function archiveReportDataset(datasetId: number, reason: string): Promise<ReportDatasetArchived> {
  return apiFetch<ReportDatasetArchived>(`/api/v1/report-datasets/${String(datasetId)}/archive`, {
    method: 'POST',
    body: JSON.stringify({ reason }),
  });
}

/** The dataset list for the page `/admin/report-datasets`. */
export function useReportDatasets(): UseQueryResult<ReportDatasetListItem[]> {
  return useQuery({ queryKey: queryKeys.reportDatasets.all(), queryFn: listReportDatasets });
}

/** Dataset description for the editor: the draft, and without it — the active revision. */
export type ReportDatasetEditor = components['schemas']['ReportDatasetEditorDto'];
export type ReportDatasetSaved = components['schemas']['ReportDatasetSavedDto'];
export type ReportDatasetCheck = components['schemas']['ReportDatasetCheckDto'];
export type DatasetDiagnostic = components['schemas']['DatasetDiagnostic'];
export type ReportDatasetAutoMap = components['schemas']['ReportDatasetAutoMapDto'];
type SaveDraftRequest = components['schemas']['SaveReportDatasetDraftRequest'];
type AutoMapRequest = components['schemas']['ReportDatasetAutoMapRequest'];

/** Error code «someone else changed the draft» or «the dataset code is taken» (409). */
export const DatasetConflictCode = 'ECR-RDS-0409';

/** Creates a dataset with a first draft (right `ReportDataset.Edit`). The body is the description; the exchange file has the same shape. */
export function createReportDataset(spec: DatasetSpec): Promise<ReportDatasetSaved> {
  return apiFetch<ReportDatasetSaved>('/api/v1/report-datasets', { method: 'POST', body: JSON.stringify(spec) });
}

/** Description for the editor. */
export function fetchDatasetEditor(datasetId: number): Promise<ReportDatasetEditor> {
  return apiFetch<ReportDatasetEditor>(`/api/v1/report-datasets/${String(datasetId)}/draft`);
}

/**
 * Dataset description for the editor page.
 *
 * ⛔ No cache between visits (`gcTime: 0`) and no background refetches: the editor takes the description into local state once, on
 * opening. From the cache it would come up from an old description (before its own save), and a fresh response would no
 * longer change anything — and the next save would go with the old `rowVersion`.
 */
export function useReportDatasetEditor(datasetId: number): UseQueryResult<ReportDatasetEditor> {
  return useQuery({
    queryKey: queryKeys.reportDatasets.editor(datasetId),
    queryFn: () => fetchDatasetEditor(datasetId),
    gcTime: 0,
    staleTime: Infinity,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  });
}

/** Saves the whole draft; `rowVersion` — the one the description was read with (`null` — there is no draft yet). */
export function saveDatasetDraft(datasetId: number, spec: DatasetSpec, rowVersion: string | null): Promise<ReportDatasetSaved> {
  return apiFetch<ReportDatasetSaved>(`/api/v1/report-datasets/${String(datasetId)}/draft`, {
    method: 'PUT',
    body: JSON.stringify({ spec, rowVersion } satisfies SaveDraftRequest),
  });
}

/** Checks the description by publication rules, saving nothing. */
export function validateDatasetDraft(datasetId: number, spec: DatasetSpec): Promise<ReportDatasetCheck> {
  return apiFetch<ReportDatasetCheck>(`/api/v1/report-datasets/${String(datasetId)}/draft/validate`, {
    method: 'POST',
    body: JSON.stringify(spec),
  });
}

/** Columns of the stable template table view, and for «External calculation» — of the flow view `rpt.cs_<Code>`. Metadata only. */
export function fetchSourceColumns(ref: SourceRef): Promise<DatasetSourceSchema> {
  const query =
    ref.shape === 'CalcSubject'
      ? new URLSearchParams({ shape: ref.shape, calcSubjectCode: ref.calcSubjectCode ?? '' })
      : new URLSearchParams({
          templateCode: ref.templateCode,
          sheetCode: ref.sheetCode,
          tableCode: ref.tableCode,
          shape: ref.shape,
        });
  return apiFetch<DatasetSourceSchema>(`/api/v1/report-datasets/source-columns?${query.toString()}`);
}

/** Source columns request — shared by dataset creation and the editor matrix. The flow is in the key instead of the table. */
export function sourceColumnsQuery(ref: SourceRef): { queryKey: readonly unknown[]; queryFn: () => Promise<DatasetSourceSchema> } {
  const calc = ref.shape === 'CalcSubject';
  return {
    queryKey: queryKeys.reportDatasets.sourceColumns(
      calc ? '' : ref.templateCode,
      calc ? '' : ref.sheetCode,
      calc ? (ref.calcSubjectCode ?? '') : ref.tableCode,
      ref.shape,
    ),
    queryFn: () => fetchSourceColumns(ref),
  };
}

/** Calculation flows for the «External calculation» source (`GET /api/v1/report-datasets/calc-subjects`, right `ReportDataset.View`). */
export function fetchCalcSubjects(): Promise<DatasetCalcSubject[]> {
  return apiFetch<DatasetCalcSubject[]>('/api/v1/report-datasets/calc-subjects');
}

/** Calculation flows list request. */
export const calcSubjectsQuery = {
  queryKey: queryKeys.reportDatasets.calcSubjects(),
  queryFn: fetchCalcSubjects,
};

/** Auto-mapping of a new source: a source column suggestion for each dataset column. */
export function automapSource(request: AutoMapRequest): Promise<ReportDatasetAutoMap> {
  return apiFetch<ReportDatasetAutoMap>('/api/v1/report-datasets/source-columns/automap', {
    method: 'POST',
    body: JSON.stringify(request),
  });
}

/** Dataset description file (`ecr-report-dataset.json`): the draft, and without it — the active revision. */
export async function fetchDatasetExport(datasetId: number): Promise<Blob> {
  const response = await apiFetchResponse(`/api/v1/report-datasets/${String(datasetId)}/export`, { method: 'GET' });
  return response.blob();
}

export type ReportDatasetPublished = components['schemas']['ReportDatasetPublishedDto'];
export type ReportDatasetRevision = components['schemas']['ReportDatasetRevisionInfo'];
type PublishRequest = components['schemas']['PublishReportDatasetRequest'];

/** Refusal code «the description does not pass the check» (422); remarks are in the `diagnostics` extension. */
export const DatasetInvalidCode = 'ECR-RDS-0422';

/** Publishes the saved draft and regenerates the dataset view (right `ReportDataset.Publish`). The reason is mandatory. */
export function publishDatasetDraft(datasetId: number, rowVersion: string, reason: string): Promise<ReportDatasetPublished> {
  return apiFetch<ReportDatasetPublished>(`/api/v1/report-datasets/${String(datasetId)}/draft/publish`, {
    method: 'POST',
    body: JSON.stringify({ rowVersion, reason } satisfies PublishRequest),
  });
}

/** Dataset revision history. */
export function useDatasetRevisions(datasetId: number): UseQueryResult<ReportDatasetRevision[]> {
  return useQuery({
    queryKey: queryKeys.reportDatasets.revisions(datasetId),
    queryFn: () => apiFetch<ReportDatasetRevision[]>(`/api/v1/report-datasets/${String(datasetId)}/revisions`),
  });
}

export type DatasetPreview = components['schemas']['DatasetPreview'];
export type DatasetPreviewRequest = components['schemas']['PreviewReportDatasetRequest'];
export type DatasetCoverageItem = components['schemas']['ReportDatasetCoverageItemDto'];
export type DatasetOutOfRangeRows = components['schemas']['DatasetOutOfRangeRows'];
export type DatasetRangeCheck = components['schemas']['DatasetRangeCheck'];

/**
 * The first data rows of the saved draft (without it — the active revision) for one project. A separate right
 * `ReportDataset.PreviewData`; the server writes each call to the security journal.
 */
export function previewDatasetDraft(datasetId: number, request: DatasetPreviewRequest): Promise<DatasetPreview> {
  return apiFetch<DatasetPreview>(`/api/v1/report-datasets/${String(datasetId)}/draft/preview`, {
    method: 'POST',
    body: JSON.stringify(request),
  });
}

/** Coverage of the active dataset revision by the current template versions: what changed in the template bypassing the dataset. */
export function useDatasetCoverage(datasetId: number, enabled: boolean): UseQueryResult<DatasetCoverageItem[]> {
  return useQuery({
    queryKey: queryKeys.reportDatasets.coverage(datasetId),
    queryFn: () => apiFetch<DatasetCoverageItem[]>(`/api/v1/report-datasets/coverage?datasetId=${String(datasetId)}`),
    enabled,
  });
}

/**
 * What publishing a template version will do to report datasets (right `Template.Publish`, no dataset rights needed).
 * It is asked every time the publish dialog opens: the version structure could have changed.
 */
export function useTemplateVersionImpact(templateVersionId: number, enabled: boolean): UseQueryResult<DatasetCoverageItem[]> {
  return useQuery({
    queryKey: queryKeys.reportDatasets.templateVersionImpact(templateVersionId),
    queryFn: () =>
      apiFetch<DatasetCoverageItem[]>(`/api/v1/report-datasets/template-version-impact/${String(templateVersionId)}`),
    enabled,
    staleTime: 0,
    gcTime: 0,
    retry: false,
  });
}

/** Rows with data outside the active revision source bounds, counts by month. Reads data — only on demand. */
/** Summary of the last nightly «rows outside bound» check: it reads the journal, not data — it can be asked on opening. */
export function useDatasetRangeCheck(datasetId: number): UseQueryResult<DatasetRangeCheck> {
  return useQuery({
    queryKey: queryKeys.reportDatasets.rangeCheck(datasetId),
    queryFn: () => apiFetch<DatasetRangeCheck>(`/api/v1/report-datasets/${String(datasetId)}/range-check`),
  });
}

export function fetchOutOfRangeRows(datasetId: number): Promise<DatasetOutOfRangeRows[]> {
  return apiFetch<DatasetOutOfRangeRows[]>(`/api/v1/report-datasets/${String(datasetId)}/out-of-range-rows`);
}

/** The reference view a source with a base (F399) starts from: the same view a join reads. */
const BASE_VIEW: Partial<Record<DatasetSourceShape, DatasetJoinKind>> = {
  Permit: 'PermitHeader',
  PermitTable: 'PermitTable',
  Registry: 'Registry',
};

/**
 * Columns a source of the description gives: of its table or flow, and of a source that starts from a permit or a registry - of
 * that reference view. Nothing is asked while it is not said what the source starts from.
 */
export function sourceSchemaQuery(
  source: DatasetSourceSpec,
): { queryKey: readonly unknown[]; queryFn: () => Promise<DatasetSourceSchema>; enabled: boolean } {
  const kind = BASE_VIEW[source.shape];
  if (kind === undefined) {
    return source.shape === 'GasComposition' ? gasColumnsQuery(source.base?.gasLevel ?? null) : { ...sourceColumnsQuery(sourceRefOf(source)), enabled: true };
  }

  const code = ((kind === 'Registry' ? source.base?.registry : source.base?.permitType) ?? '').trim();
  const table = kind === 'PermitTable' ? (source.base?.table ?? '').trim() : null;
  return {
    queryKey: queryKeys.reportDatasets.joinColumns(kind, code, table),
    queryFn: () => fetchJoinColumns(kind, code, table),
    enabled: code.length > 0 && table !== '',
  };
}

/** Columns of a level of the gas composition; the server knows which registry has the role of the level. */
function gasColumnsQuery(level: DatasetGasLevel | null): ReturnType<typeof sourceSchemaQuery> {
  return {
    queryKey: queryKeys.reportDatasets.sourceColumns('', '', level ?? '', 'GasComposition'),
    queryFn: () =>
      apiFetch<DatasetSourceSchema>(
        `/api/v1/report-datasets/source-columns?${new URLSearchParams({ shape: 'GasComposition', gasLevel: level ?? '' }).toString()}`,
      ),
    enabled: level !== null,
  };
}

function fetchJoinColumns(kind: DatasetJoinKind | null, code: string, table: string | null): Promise<DatasetSourceSchema> {
  const query = new URLSearchParams({ code });
  if (kind !== null) {
    query.set('kind', kind);
  }

  if (table !== null && table.length > 0) {
    query.set('table', table);
  }

  return apiFetch<DatasetSourceSchema>(`/api/v1/report-datasets/join-columns?${query.toString()}`);
}

/**
 * Target columns of a described join. «Another document table» is the stable table view of the SAME template, so its
 * columns are returned by the source columns request; the other kinds — `join-columns`. Without a complete target the request does not go.
 */
export function useJoinTargetColumns(join: DatasetJoinSpec | undefined, templateCode: string): UseQueryResult<DatasetSourceSchema> {
  const sibling = join?.kind === 'TemplateTable';
  const sheet = (join?.target.sheet ?? '').trim();
  const siblingTable = (join?.target.table ?? '').trim();
  const code = (join === undefined || sibling ? '' : ((join.kind === 'Registry' ? join.target.registry : join.target.permitType) ?? '')).trim();
  const table = join?.kind === 'PermitTable' ? (join.target.table ?? '').trim() : null;
  const kind = join?.kind ?? null;
  return useQuery({
    queryKey: sibling
      ? queryKeys.reportDatasets.sourceColumns(templateCode, sheet, siblingTable, 'Wide')
      : queryKeys.reportDatasets.joinColumns(kind, code, table),
    queryFn: () => {
      if (sibling) {
        return fetchSourceColumns({ templateCode, sheetCode: sheet, tableCode: siblingTable, shape: 'Wide' });
      }

      return fetchJoinColumns(kind, code, table);
    },
    enabled:
      join !== undefined &&
      (sibling
        ? templateCode.length > 0 && sheet.length > 0 && siblingTable.length > 0
        : code.length > 0 && (kind !== 'PermitTable' || (table !== null && table.length > 0))),
    retry: false,
  });
}

export type DatasetJoinCardinality = components['schemas']['DatasetJoinCardinality'];
type CheckJoinRequest = components['schemas']['CheckReportDatasetJoinRequest'];

/**
 * Join view columns: a permit header or table, a register; `kind` `null` — the source template document header `code`. Metadata
 * only. Without a code (and without a table for a permit table) the request does not go.
 */
export function useJoinColumns(kind: DatasetJoinKind | null, code: string, table: string | null): UseQueryResult<DatasetSourceSchema> {
  const codeText = code.trim();
  const tableText = table === null ? null : table.trim();
  return useQuery({
    queryKey: queryKeys.reportDatasets.joinColumns(kind, codeText, tableText),
    queryFn: () => fetchJoinColumns(kind, codeText, tableText),
    enabled: codeText.length > 0 && (kind !== 'PermitTable' || (tableText !== null && tableText.length > 0)),
    retry: false,
  });
}

/** Cardinality of a SAVED draft join: source rows, unpaired, multiplied. Reads data — only on demand. */
export function checkDatasetJoin(datasetId: number, sourceOrdinal: number, alias: string): Promise<DatasetJoinCardinality> {
  return apiFetch<DatasetJoinCardinality>(`/api/v1/report-datasets/${String(datasetId)}/draft/check-join`, {
    method: 'POST',
    body: JSON.stringify({ sourceOrdinal, alias } satisfies CheckJoinRequest),
  });
}

/** PI-FLOW-B (`D-600`): the dataset column chain — from the column to the methodology, its inputs, the collection entity and the source. */
export type ColumnChain = components['schemas']['ReportDatasetColumnChainDto'];
export type ColumnChainBranch = components['schemas']['ColumnChainBranchDto'];
export type ColumnChainCollector = components['schemas']['ColumnChainCollectorDto'];

/**
 * «Show chain» (`GET /api/v1/report-datasets/{id}/column-chain`, right `ReportDataset.View`): by the SAVED draft
 * (without it — by the active revision). Metadata only.
 */
export function useColumnChain(datasetId: number, column: string, enabled: boolean): UseQueryResult<ColumnChain> {
  return useQuery({
    // Under the dataset prefix (`queryKeys.reportDatasets`): saving a draft, which resets `['reportDatasets', id]`, resets the chain too.
    queryKey: ['reportDatasets', datasetId, 'columnChain', column] as const,
    queryFn: () =>
      apiFetch<ColumnChain>(
        `/api/v1/report-datasets/${String(datasetId)}/column-chain?${new URLSearchParams({ column }).toString()}`,
      ),
    enabled,
    retry: false,
  });
}

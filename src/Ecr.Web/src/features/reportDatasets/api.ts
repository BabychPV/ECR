import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch, apiFetchResponse } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import type { DatasetCalcSubject, DatasetJoinKind, DatasetJoinSpec, DatasetSourceSchema, DatasetSpec, SourceRef } from './draftModel';

/** Рядок переліку звітних наборів. */
export type ReportDatasetListItem = components['schemas']['ReportDatasetListItem'];

/**
 * Перелік звітних наборів (`GET /api/v1/report-datasets`, право `ReportDataset.View`). Архівні набори приходять усі
 * (`includeArchived`): сторінка ховає їх за фільтром «архівні», а не окремим запитом.
 */
export function listReportDatasets(): Promise<ReportDatasetListItem[]> {
  return apiFetch<ReportDatasetListItem[]>('/api/v1/report-datasets?includeArchived=true');
}

export type ReportDatasetArchived = components['schemas']['ReportDatasetArchivedDto'];

/** Видаляє набір, який ніколи не публікувався (`DELETE`, право `ReportDataset.Edit`). Опублікований — 409. */
export function deleteReportDataset(datasetId: number): Promise<void> {
  return apiFetch<void>(`/api/v1/report-datasets/${String(datasetId)}`, { method: 'DELETE' });
}

/**
 * Архівує опублікований набір: вʼюха зникає, редакції лишаються. 409 `inUse` — вʼюху читають інші обʼєкти бази, у
 * розширенні `dependants` їхній перелік.
 */
export function archiveReportDataset(datasetId: number, reason: string): Promise<ReportDatasetArchived> {
  return apiFetch<ReportDatasetArchived>(`/api/v1/report-datasets/${String(datasetId)}/archive`, {
    method: 'POST',
    body: JSON.stringify({ reason }),
  });
}

/** Перелік наборів для сторінки `/admin/report-datasets`. */
export function useReportDatasets(): UseQueryResult<ReportDatasetListItem[]> {
  return useQuery({ queryKey: queryKeys.reportDatasets.all(), queryFn: listReportDatasets });
}

/** Опис набору для редактора: чернетка, а без неї — діюча редакція. */
export type ReportDatasetEditor = components['schemas']['ReportDatasetEditorDto'];
export type ReportDatasetSaved = components['schemas']['ReportDatasetSavedDto'];
export type ReportDatasetCheck = components['schemas']['ReportDatasetCheckDto'];
export type DatasetDiagnostic = components['schemas']['DatasetDiagnostic'];
export type ReportDatasetAutoMap = components['schemas']['ReportDatasetAutoMapDto'];
type SaveDraftRequest = components['schemas']['SaveReportDatasetDraftRequest'];
type AutoMapRequest = components['schemas']['ReportDatasetAutoMapRequest'];

/** Код помилки «чернетку змінив хтось інший» або «код набору зайнятий» (409). */
export const DatasetConflictCode = 'ECR-RDS-0409';

/** Створює набір із першою чернеткою (право `ReportDataset.Edit`). Тіло — опис; файл обміну має ту саму форму. */
export function createReportDataset(spec: DatasetSpec): Promise<ReportDatasetSaved> {
  return apiFetch<ReportDatasetSaved>('/api/v1/report-datasets', { method: 'POST', body: JSON.stringify(spec) });
}

/** Опис для редактора. */
export function fetchDatasetEditor(datasetId: number): Promise<ReportDatasetEditor> {
  return apiFetch<ReportDatasetEditor>(`/api/v1/report-datasets/${String(datasetId)}/draft`);
}

/**
 * Опис набору для сторінки редактора.
 *
 * ⛔ Без кешу між відвідинами (`gcTime: 0`) і без фонових перечитувань: редактор бере опис у локальний стан один раз, на
 * відкритті. Із кешу він піднявся б зі старого опису (до власного ж збереження), а свіжа відповідь уже нічого б не
 * змінила — і наступне збереження пішло б зі старою `rowVersion`.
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

/** Зберігає чернетку цілком; `rowVersion` — та, з якою опис читали (`null` — чернетки ще немає). */
export function saveDatasetDraft(datasetId: number, spec: DatasetSpec, rowVersion: string | null): Promise<ReportDatasetSaved> {
  return apiFetch<ReportDatasetSaved>(`/api/v1/report-datasets/${String(datasetId)}/draft`, {
    method: 'PUT',
    body: JSON.stringify({ spec, rowVersion } satisfies SaveDraftRequest),
  });
}

/** Перевіряє опис правилами публікації, нічого не зберігаючи. */
export function validateDatasetDraft(datasetId: number, spec: DatasetSpec): Promise<ReportDatasetCheck> {
  return apiFetch<ReportDatasetCheck>(`/api/v1/report-datasets/${String(datasetId)}/draft/validate`, {
    method: 'POST',
    body: JSON.stringify(spec),
  });
}

/** Колонки стабільної вʼюхи таблиці шаблону, а для «Зовнішнього розрахунку» — вʼюхи потоку `rpt.cs_<Код>`. Лише метадані. */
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

/** Запит колонок джерела — спільний для створення набору й матриці редактора. Потік — у ключі замість таблиці. */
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

/** Потоки розрахунку для джерела «Зовнішній розрахунок» (`GET /api/v1/report-datasets/calc-subjects`, право `ReportDataset.View`). */
export function fetchCalcSubjects(): Promise<DatasetCalcSubject[]> {
  return apiFetch<DatasetCalcSubject[]>('/api/v1/report-datasets/calc-subjects');
}

/** Запит переліку потоків розрахунку. */
export const calcSubjectsQuery = {
  queryKey: queryKeys.reportDatasets.calcSubjects(),
  queryFn: fetchCalcSubjects,
};

/** Автомапінг нового джерела: пропозиція колонки джерела на кожну колонку набору. */
export function automapSource(request: AutoMapRequest): Promise<ReportDatasetAutoMap> {
  return apiFetch<ReportDatasetAutoMap>('/api/v1/report-datasets/source-columns/automap', {
    method: 'POST',
    body: JSON.stringify(request),
  });
}

/** Файл опису набору (`ecr-report-dataset.json`): чернетка, а без неї — діюча редакція. */
export async function fetchDatasetExport(datasetId: number): Promise<Blob> {
  const response = await apiFetchResponse(`/api/v1/report-datasets/${String(datasetId)}/export`, { method: 'GET' });
  return response.blob();
}

export type ReportDatasetPublished = components['schemas']['ReportDatasetPublishedDto'];
export type ReportDatasetRevision = components['schemas']['ReportDatasetRevisionInfo'];
type PublishRequest = components['schemas']['PublishReportDatasetRequest'];

/** Код відмови «опис не проходить перевірку» (422); зауваження — у розширенні `diagnostics`. */
export const DatasetInvalidCode = 'ECR-RDS-0422';

/** Публікує збережену чернетку й перегенеровує вʼюху набору (право `ReportDataset.Publish`). Причина обовʼязкова. */
export function publishDatasetDraft(datasetId: number, rowVersion: string, reason: string): Promise<ReportDatasetPublished> {
  return apiFetch<ReportDatasetPublished>(`/api/v1/report-datasets/${String(datasetId)}/draft/publish`, {
    method: 'POST',
    body: JSON.stringify({ rowVersion, reason } satisfies PublishRequest),
  });
}

/** Історія редакцій набору. */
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
 * Перші рядки даних збереженої чернетки (без неї — діючої редакції) для одного проєкту. Окреме право
 * `ReportDataset.PreviewData`; кожен виклик сервер пише в журнал безпеки.
 */
export function previewDatasetDraft(datasetId: number, request: DatasetPreviewRequest): Promise<DatasetPreview> {
  return apiFetch<DatasetPreview>(`/api/v1/report-datasets/${String(datasetId)}/draft/preview`, {
    method: 'POST',
    body: JSON.stringify(request),
  });
}

/** Покриття діючої редакції набору чинними версіями шаблонів: що в шаблоні змінилось повз набір. */
export function useDatasetCoverage(datasetId: number, enabled: boolean): UseQueryResult<DatasetCoverageItem[]> {
  return useQuery({
    queryKey: queryKeys.reportDatasets.coverage(datasetId),
    queryFn: () => apiFetch<DatasetCoverageItem[]>(`/api/v1/report-datasets/coverage?datasetId=${String(datasetId)}`),
    enabled,
  });
}

/**
 * Що публікація версії шаблону зробить зі звітними наборами (право `Template.Publish`, прав на набори не треба).
 * Питається щоразу, коли відкривається діалог публікації: структура версії могла змінитись.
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

/** Рядки з даними поза межами джерел діючої редакції, кількості за місяцями. Читає дані — лише на вимогу. */
/** Підсумок останньої нічної перевірки «рядки поза межею»: читає журнал, а не дані — можна питати при відкритті. */
export function useDatasetRangeCheck(datasetId: number): UseQueryResult<DatasetRangeCheck> {
  return useQuery({
    queryKey: queryKeys.reportDatasets.rangeCheck(datasetId),
    queryFn: () => apiFetch<DatasetRangeCheck>(`/api/v1/report-datasets/${String(datasetId)}/range-check`),
  });
}

export function fetchOutOfRangeRows(datasetId: number): Promise<DatasetOutOfRangeRows[]> {
  return apiFetch<DatasetOutOfRangeRows[]>(`/api/v1/report-datasets/${String(datasetId)}/out-of-range-rows`);
}

/**
 * Колонки цілі описаного приєднання. «Інша таблиця документа» — стабільна вʼюха таблиці ТОГО САМОГО шаблону, тож її
 * колонки віддає запит колонок джерела; решта видів — `join-columns`. Без повної цілі запит не йде.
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

      const query = new URLSearchParams({ code });
      if (kind !== null) {
        query.set('kind', kind);
      }

      if (table !== null && table.length > 0) {
        query.set('table', table);
      }

      return apiFetch<DatasetSourceSchema>(`/api/v1/report-datasets/join-columns?${query.toString()}`);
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
 * Колонки вʼюхи приєднання: шапка чи таблиця дозволу, реєстр; `kind` `null` — шапка документа шаблону `code`. Лише
 * метадані. Без коду (і без таблиці для таблиці дозволу) запит не йде.
 */
export function useJoinColumns(kind: DatasetJoinKind | null, code: string, table: string | null): UseQueryResult<DatasetSourceSchema> {
  const codeText = code.trim();
  const tableText = table === null ? null : table.trim();
  return useQuery({
    queryKey: queryKeys.reportDatasets.joinColumns(kind, codeText, tableText),
    queryFn: () => {
      const query = new URLSearchParams({ code: codeText });
      if (kind !== null) {
        query.set('kind', kind);
      }

      if (tableText !== null && tableText.length > 0) {
        query.set('table', tableText);
      }

      return apiFetch<DatasetSourceSchema>(`/api/v1/report-datasets/join-columns?${query.toString()}`);
    },
    enabled: codeText.length > 0 && (kind !== 'PermitTable' || (tableText !== null && tableText.length > 0)),
    retry: false,
  });
}

/** Кратність приєднання ЗБЕРЕЖЕНОЇ чернетки: рядків джерела, без пари, розмножених. Читає дані — лише на вимогу. */
export function checkDatasetJoin(datasetId: number, sourceOrdinal: number, alias: string): Promise<DatasetJoinCardinality> {
  return apiFetch<DatasetJoinCardinality>(`/api/v1/report-datasets/${String(datasetId)}/draft/check-join`, {
    method: 'POST',
    body: JSON.stringify({ sourceOrdinal, alias } satisfies CheckJoinRequest),
  });
}

/** PI-FLOW-B (`D-600`): ланцюг колонки набору — від колонки до методології, її входів, сутності збору й джерела. */
export type ColumnChain = components['schemas']['ReportDatasetColumnChainDto'];
export type ColumnChainBranch = components['schemas']['ColumnChainBranchDto'];
export type ColumnChainCollector = components['schemas']['ColumnChainCollectorDto'];

/**
 * «Показати ланцюг» (`GET /api/v1/report-datasets/{id}/column-chain`, право `ReportDataset.View`): за ЗБЕРЕЖЕНОЮ чернеткою
 * (без неї — за діючою редакцією). Лише метадані.
 */
export function useColumnChain(datasetId: number, column: string, enabled: boolean): UseQueryResult<ColumnChain> {
  return useQuery({
    // Під префіксом набору (`queryKeys.reportDatasets`): збереження чернетки, що скидає `['reportDatasets', id]`, скидає й ланцюг.
    queryKey: ['reportDatasets', datasetId, 'columnChain', column] as const,
    queryFn: () =>
      apiFetch<ColumnChain>(
        `/api/v1/report-datasets/${String(datasetId)}/column-chain?${new URLSearchParams({ column }).toString()}`,
      ),
    enabled,
    retry: false,
  });
}

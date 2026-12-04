import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';

/** Рядок переліку звітних наборів. */
export type ReportDatasetListItem = components['schemas']['ReportDatasetListItem'];

/** Перелік звітних наборів (`GET /api/v1/report-datasets`, право `ReportDataset.View`). */
export function listReportDatasets(): Promise<ReportDatasetListItem[]> {
  return apiFetch<ReportDatasetListItem[]>('/api/v1/report-datasets');
}

/** Перелік наборів для сторінки `/admin/report-datasets`. */
export function useReportDatasets(): UseQueryResult<ReportDatasetListItem[]> {
  return useQuery({ queryKey: queryKeys.reportDatasets.all(), queryFn: listReportDatasets });
}

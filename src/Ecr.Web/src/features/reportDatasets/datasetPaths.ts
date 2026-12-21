/**
 * Addresses of the report datasets section for `features/reportDatasets` components.
 *
 * ⛔ Not `routes.adminReportDatasets.path`: `features` does not import the route registry (`features ↛ app`). The match with the registry
 * is guarded by `app/__tests__/routeConfig.test.ts`.
 */
export const ReportDatasetsPath = '/admin/report-datasets';

/** Dataset editor address: `/admin/report-datasets/:id`. */
export function datasetEditorPath(datasetId: number): string {
  return `${ReportDatasetsPath}/${String(datasetId)}`;
}

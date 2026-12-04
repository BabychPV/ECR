/**
 * Адреси розділу звітних наборів для компонентів `features/reportDatasets`.
 *
 * ⛔ Не `routes.adminReportDatasets.path`: `features` не імпортує реєстр маршрутів (`features ↛ app`). Збіг із реєстром
 * стереже `app/__tests__/routeConfig.test.ts`.
 */
export const ReportDatasetsPath = '/admin/report-datasets';

/** Адреса редактора набору: `/admin/report-datasets/:id`. */
export function datasetEditorPath(datasetId: number): string {
  return `${ReportDatasetsPath}/${String(datasetId)}`;
}

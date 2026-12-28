import type { APIRequestContext, Page } from '@playwright/test';

/**
 * Invented remarks about the source document HSE400 for the picture of the Issues panel: a document that really reads another one would show
 * them in every other picture too. Only the reading answer is replaced, the stand is not changed.
 */
export async function serveSourceIssues(page: Page, request: APIRequestContext, documentId: number, year: number): Promise<void> {
  const tables = await (await request.get(`/api/v1/documents/${String(documentId)}/tables?periodKey=${String(year * 100 + 1)}`)).json() as
    { tableInstanceId: number; tableCode: string }[];
  const instance = tables.find((table) => table.tableCode === 'T11')?.tableInstanceId ?? 0;
  const slice = await (await request.get(`/api/v1/documents/${String(documentId)}/tables/${String(instance)}`)).json() as { rows: { rowKey: string }[] };
  const at = `${String(year + 1)}-01-20T08:00:00Z`;
  const source = (kind: string, month: number, approved: boolean): Record<string, unknown> => ({
    kind, monthNumber: month, approvedAt: approved ? at : null, approvedSheets: null, rows: null, sourceApprovedAt: approved ? `${String(year + 1)}-01-25T08:00:00Z` : null,
    sourceChangedAt: null, sourceDocumentId: documentId, sourceDocumentKey: 'HSE400-NORTH', sourcePeriodKey: year * 100 + month, sourcePeriodKind: 'Monthly',
    sourceProjectCode: 'HSE400', streams: null,
  });
  // Boiler 1 and Boiler 2 in April.
  const noData = slice.rows.slice(0, 2).map((row, index) => ({
    columnCode: 'M04', columnHeaderL10n: { values: { en: 'April', ru: 'Апрель', kz: 'Сәуір' } }, dependentCount: 0, errorCode: 'ECR-TPL-2107',
    formula: 'DOCVALUE("HSE400")', inputs: [], kind: 'Error', monthNumber: 4, rowKey: row.rowKey, rowLabelL10n: null, rowNumber: index + 1,
    sheetCopyId: null, since: at, source: null, sourceTemplateCode: 'HSE400', tableCode: 'T11',
  }));

  await page.route(/\/api\/v1\/documents\/\d+\/calculation-issues/, async (route) => {
    const response = await route.fetch();
    const body = await response.json() as Record<string, unknown>;
    await route.fulfill({
      response,
      json: {
        ...body, formulaErrors: noData, formulaErrorTotal: noData.length,
        sourceIssues: [source('SourceMonthNotApproved', 5, false), source('SourceChangedAfterApproval', 1, true)],
      },
    });
  });
}

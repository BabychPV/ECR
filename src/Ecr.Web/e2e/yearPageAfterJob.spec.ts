import { randomBytes } from 'node:crypto';
import { expect, test, type APIRequestContext, type APIResponse, type Locator, type Page } from '@playwright/test';

/**
 * fx-year-page-stale-after-job: a year document is open on January; a job writes only November. The page shows the new number without a
 * reload, and «Recalculated» never stands over the old one. The result is in ANOTHER table (`[S1].[T1].[R1].[M11] * 2`): a formula of the
 * same row is shown at once by the save itself and would hide the defect.
 * ⛔ Without a stand the file FAILS (sign-in and API calls), it does not skip (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const Months = [2, 11, 12] as const;
const two = (month: number): string => String(month).padStart(2, '0');

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1000)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

async function arrange(request: APIRequestContext): Promise<{ documentId: number; anchor: number }> {
  const year = new Date().getUTCFullYear() - 1;
  const stamp = `${String(Date.now())}${randomBytes(2).toString('hex')}`;
  const template = await ok<{ templateId: number }>(await request.post('/api/v1/templates', { data: { code: `E2EYJ${stamp}`, nameL10n: { en: `E2E year job ${stamp}` } } }), 'template');
  const version = await ok<{ versionId: number }>(await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }), 'version');
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'layout');
  await ok(await request.put(`${base}/sheets/S1`, { data: { nameL10n: { en: 'Fuel' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
  const column = (ordinal: number, header: string, dataType: string, month: number): Record<string, unknown> => ({
    headerL10n: { en: header }, ordinal, dataType, isRequired: false, isReadOnly: false, isHidden: false, precision: 18, scale: 2, defaultValue: null, displayFormat: null,
    lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null, isMonthColumn: true, monthNumber: month,
  });
  const tables: Record<string, number> = {};
  for (const [ordinal, code, name] of [[0, 'T1', 'Input'], [1, 'T2', 'Result']] as const) {
    const table = await ok<{ id: number }>(
      await request.put(`${base}/sheets/S1/tables/${code}`, { data: { nameL10n: { en: name }, ordinal, layoutKind: 'MonthsInColumns', rowMode: 'Fixed', maxDynamicRows: null } }), `table ${code}`);
    tables[code] = table.id;
    await ok(await request.put(`${base}/tables/${String(table.id)}/rows/R1`, { data: { labelL10n: { en: 'Row 1' }, ordinal: 1, rowKind: 'Item', parentRowKey: null, isReadOnly: false } }), `row of ${code}`);
    for (const [i, month] of Months.entries()) {
      await ok(await request.put(`${base}/tables/${String(table.id)}/columns/${code === 'T1' ? 'M' : 'F'}${two(month)}`, { data: column(i, `${name} ${two(month)}`, code === 'T1' ? 'Decimal' : 'Formula', month) }), `column ${two(month)}`);
    }
  }
  const draft = await ok<{ sheets: { tables: { id: number; columns: { id: number; code: string }[] }[] }[] }>(await request.get(`${base}/structure`), 'draft structure');
  const results = draft.sheets[0]?.tables.find((table) => table.id === tables['T2']);
  for (const month of Months) {
    const id = results?.columns.find((candidate) => candidate.code === `F${two(month)}`)?.id ?? 0;
    await ok(await request.put(`${base}/tables/${String(tables['T2'])}/formulas/column/${String(id)}`, { data: { dialect: 'Template', expression: `[S1].[T1].[R1].[M${two(month)}] * 2` } }), `formula ${two(month)}`);
  }
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: a year page after a job' } }), 'publish');
  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', { data: { code: `E2EYJP${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 } }), 'policy');
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: { documentAccessMode: 'Legacy', code: `E2EYJPrj${stamp}`, nameL10n: { en: `E2E year job ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC', templateVersionId: version.versionId, periodPolicyId: policy.id, year },
    }), 'project');
  await ok(await request.put(`/api/v1/projects/${String(project.projectId)}/window`, { data: { offsetDays: 3600, reason: 'e2e: wide project window' } }), 'window');
  await ok(await request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'activation');
  const structure = await ok<{ sheets: { id: number }[] }>(await request.get(`${base}/structure`), 'structure');
  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', { data: { projectId: project.projectId, sheetDefIds: structure.sheets.map((s) => s.id), templateVersionId: version.versionId } }), 'document');
  for (let m = 1; m <= 12; m += 1) await ok(await request.get(`/api/v1/documents/${String(document.documentId)}/tables?periodKey=${String(year * 100 + m)}`), 'tables');

  return { documentId: document.documentId, anchor: year * 100 + 1 };
}

/** The cell of a column by its header, in whichever grid of the page has it. */
async function cell(page: Page, header: string): Promise<Locator> {
  const grid = page.locator('revo-grid').filter({ has: page.locator('.rgHeaderCell', { hasText: header }) }).first();
  const column = await grid.locator('.rgHeaderCell', { hasText: header }).first().getAttribute('data-rgcol');

  return grid.locator(`revogr-data[type="rgRow"] .rgCell[data-rgcol="${String(column)}"][data-rgrow="0"]`).last();
}

test('yearPageAfterJob: a job that wrote only November (February, December) shows its number on the page opened on January, without a reload', async ({ page }) => {
  await ok(await page.request.post('/api/v1/login/local', { data: Admin }), 'sign-in');
  const { documentId, anchor } = await arrange(page.request);
  await page.setViewportSize({ width: 1600, height: 1000 });
  let loads = 0;
  page.on('load', () => { loads += 1; });
  await page.goto(`/documents/${String(documentId)}?periodKey=${String(anchor)}&sheet=S1`);
  await expect(page.locator('revo-grid')).toHaveCount(2, { timeout: 90_000 });
  await expect(page.locator('.rgHeaderCell', { hasText: 'Result 11' })).toBeVisible({ timeout: 60_000 });
  await page.waitForTimeout(3_000);
  const loaded = loads;

  let value = 20;
  for (const month of [11, 2, 12]) {
    value += 1;
    const input = await cell(page, `Input ${two(month)}`);
    await input.click();
    await page.keyboard.type(String(value));
    await page.keyboard.press('Enter');
    // The person goes on typing while the job runs: the unfinished text stays.
    const next = await cell(page, `Input ${two(month === 11 ? 2 : 11)}`);
    await next.click();
    await page.keyboard.type('77');
    await expect(await cell(page, `Result ${two(month)}`), `month ${String(month)}: the result of the job`).toHaveText(new RegExp(`^${String(value * 2)}(\\.0+)?$`), { timeout: 45_000 });
    await expect(page.locator('revo-grid .edit-input-wrapper input').first(), 'the text being typed').toHaveValue('77');
    await page.keyboard.press('Escape');
  }
  expect(loads, 'the page was not reloaded').toBe(loaded);
});

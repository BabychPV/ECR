import { randomBytes } from 'node:crypto';
import { expect, test, type APIRequestContext, type APIResponse, type Locator, type Page } from '@playwright/test';

/**
 * fx-year-page-stale-after-job: a year document is open on January; a job writes only November. The page shows the new number without a
 * reload. The result is read in ANOTHER row (R2: `[S1].[T1].[R1].[M11] * 2`): a formula of the edited row is shown at once by the save itself
 * and would hide the defect.
 * ⛔ Without a stand the file FAILS (sign-in and API calls), it does not skip (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const Months = [2, 11, 12] as const;
interface Shape { readonly sheet: string; readonly table: string; readonly months: readonly number[]; readonly resultsFirst: boolean; readonly unit: boolean }
const First: Shape = { sheet: 'S1', table: 'T1', months: Months, resultsFirst: false, unit: false };
/** A template of another shape: other months, the results before the inputs, a unit in the header, another sheet and table code. */
const Second: Shape = { sheet: 'FLOWS', table: 'BY_MONTH', months: [3, 6, 9], resultsFirst: true, unit: true };
const two = (month: number): string => String(month).padStart(2, '0');

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1000)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

async function arrange(request: APIRequestContext, { sheet, table: tableCode, months, resultsFirst, unit }: Shape = First): Promise<{ documentId: number; anchor: number }> {
  const year = new Date().getUTCFullYear() - 1;
  const stamp = `${String(Date.now())}${randomBytes(2).toString('hex')}`;
  const template = await ok<{ templateId: number }>(await request.post('/api/v1/templates', { data: { code: `E2EYJ${stamp}`, nameL10n: { en: `E2E year job ${stamp}` } } }), 'template');
  const version = await ok<{ versionId: number }>(await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }), 'version');
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'layout');
  await ok(await request.put(`${base}/sheets/${sheet}`, { data: { nameL10n: { en: 'Fuel' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
  const unitId = unit ? ((await ok<{ id: number }[]>(await request.get('/api/v1/units'), 'units'))[0]?.id ?? null) : null;
  const column = (ordinal: number, header: string, dataType: string, month: number): Record<string, unknown> => ({
    headerL10n: { en: header }, ordinal, dataType, isRequired: false, isReadOnly: false, isHidden: false, precision: 18, scale: 2, defaultValue: null, displayFormat: null,
    lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId, isMonthColumn: true, monthNumber: month,
  });
  const table = await ok<{ id: number }>(
    await request.put(`${base}/sheets/${sheet}/tables/${tableCode}`, { data: { nameL10n: { en: 'Fuel by month' }, ordinal: 0, layoutKind: 'MonthsInColumns', rowMode: 'Fixed', maxDynamicRows: null } }), 'table');
  const api = `${base}/tables/${String(table.id)}`;
  for (const n of [1, 2]) {
    await ok(await request.put(`${api}/rows/R${String(n)}`, { data: { labelL10n: { en: `Row ${String(n)}` }, ordinal: n, rowKind: 'Item', parentRowKey: null, isReadOnly: false } }), `row ${String(n)}`);
  }
  for (const [i, month] of months.entries()) {
    await ok(await request.put(`${api}/columns/M${two(month)}`, { data: column(resultsFirst ? i + months.length : i, `Input ${two(month)}`, 'Decimal', month) }), `input ${two(month)}`);
    await ok(await request.put(`${api}/columns/F${two(month)}`, { data: column(resultsFirst ? i : i + months.length, `Result ${two(month)}`, 'Formula', month) }), `result ${two(month)}`);
  }
  const draft = await ok<{ sheets: { tables: { columns: { id: number; code: string }[] }[] }[] }>(await request.get(`${base}/structure`), 'draft structure');
  for (const month of months) {
    const id = draft.sheets[0]?.tables[0]?.columns.find((candidate) => candidate.code === `F${two(month)}`)?.id ?? 0;
    await ok(await request.put(`${api}/formulas/column/${String(id)}`, { data: { dialect: 'Template', expression: `[${sheet}].[${tableCode}].[R1].[M${two(month)}] * 2` } }), `formula ${two(month)}`);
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

/** The cell of a column by its header; `row` - 0 for R1, 1 for R2. */
async function cell(page: Page, header: string, row: number): Promise<Locator> {
  // `aria-colindex` is global; `data-rgcol` starts again in the scrolled part when the row names are pinned.
  const column = await page.locator('revo-grid .rgHeaderCell[aria-colindex]', { hasText: header }).first().getAttribute('aria-colindex');

  return page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[aria-colindex="${String(column)}"][data-rgrow="${String(row)}"]`).first();
}

test('yearPageAfterJob: a job that wrote only November (February, December) shows its number on the page opened on January, without a reload', async ({ page }) => {
  await ok(await page.request.post('/api/v1/login/local', { data: Admin }), 'sign-in');
  const { documentId, anchor } = await arrange(page.request);
  await page.setViewportSize({ width: 1600, height: 1000 });
  let loads = 0;
  page.on('load', () => { loads += 1; });
  await page.goto(`/documents/${String(documentId)}?periodKey=${String(anchor)}&sheet=S1`);
  await expect(page.locator('revo-grid').first()).toBeVisible({ timeout: 90_000 });
  await expect(page.locator('.rgHeaderCell', { hasText: 'Result 11' })).toBeVisible({ timeout: 60_000 });
  await page.waitForTimeout(3_000);
  const loaded = loads;

  const recalculated = page.locator('[data-recalc-status="succeeded"]');
  const edit = async (month: number, value: number): Promise<void> => {
    await (await cell(page, `Input ${two(month)}`, 0)).click();
    await page.keyboard.type(String(value));
    await page.keyboard.press('Enter');
  };
  const shows = (value: number): RegExp => new RegExp(`^${String(value)}(\\.0+)?$`);

  // November, February, December: the number comes by itself.
  for (const [month, value] of [[11, 21], [2, 22], [12, 23]] as const) {
    await edit(month, value);
    await expect(await cell(page, `Result ${two(month)}`, 1), `month ${String(month)}: the result of the job`).toHaveText(shows(value * 2), { timeout: 45_000 });
    await expect(recalculated).toBeVisible({ timeout: 15_000 });
  }

  // The person goes on typing while the job runs: new rows wait for the editor (a redraw would lose the text), and until then nothing says
  // «Recalculated» over the old number. The editor closes - the number is there.
  // The job is slowed down: its answer comes while the editor is open.
  await page.route('**/settle?*', async (route) => { await new Promise((resolve) => setTimeout(resolve, 2_500)); await route.continue(); });
  const settled = page.waitForResponse((response) => response.url().includes('/settle') && response.ok(), { timeout: 60_000 });
  await edit(11, 31);
  // The grid steps down ~70 ms after Enter; a click before that is followed by the step and lands on the total row. No person is that fast.
  await page.waitForTimeout(300);
  await (await cell(page, 'Input 02', 1)).click();
  await page.keyboard.type('77');
  const typed = page.locator('revo-grid .edit-input-wrapper input').first();
  await expect(typed, 'the editor is open').toHaveValue('77', { timeout: 2_000 });
  await settled;
  await page.waitForTimeout(1_500);
  await expect(typed, 'the text being typed').toHaveValue('77');
  await expect(await cell(page, 'Result 11', 1)).toHaveText(shows(42));
  await expect(recalculated, '«Recalculated» over the old number').toHaveCount(0);
  await expect(page.locator('[data-recalc-status="held"]'), 'says when the number will appear').toBeVisible();
  await page.keyboard.press('Escape');
  await expect(await cell(page, 'Result 11', 1), 'the number after the editor has closed').toHaveText(shows(62), { timeout: 5_000 });
  await expect(recalculated).toBeVisible();
  expect(loads, 'the page was not reloaded').toBe(loaded);
});

test('yearPageAfterJob: the same with a template of another shape', async ({ page }) => {
  await ok(await page.request.post('/api/v1/login/local', { data: Admin }), 'sign-in');
  const { documentId, anchor } = await arrange(page.request, Second);
  await page.setViewportSize({ width: 1600, height: 1000 });
  await page.goto(`/documents/${String(documentId)}?periodKey=${String(anchor)}`);
  await expect(page.locator('.rgHeaderCell', { hasText: 'Result 06' })).toBeVisible({ timeout: 90_000 });
  await page.waitForTimeout(3_000);
  for (const [month, value] of [[6, 21], [9, 22], [3, 23]] as const) {
    await (await cell(page, `Input ${two(month)}`, 0)).click();
    await page.keyboard.type(String(value));
    await page.keyboard.press('Enter');
    await expect(await cell(page, `Result ${two(month)}`, 1), `month ${String(month)}: the result of the job`).toHaveText(new RegExp(`^${String(value * 2)}(\\.0+)?$`), { timeout: 45_000 });
  }
});

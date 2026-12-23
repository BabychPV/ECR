import { randomBytes } from 'node:crypto';
import { mkdirSync } from 'node:fs';
import { expect, test, type APIRequestContext, type APIResponse } from '@playwright/test';

/**
 * fx-returned-reason-year-strip: a person whose month was returned sees why and can reply, wherever that month was picked - in the
 * strip of a year document, by a link, or in a monthly document. Status, reason and «Reply» belong to the chosen month.
 * ⛔ Without a stand the file FAILS (sign-in and API calls), it does not skip (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const Shots = 'test-results/returned-reason';

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1000)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

async function post(request: APIRequestContext, url: string, data: unknown, what: string): Promise<void> {
  for (let attempt = 0; attempt < 60; attempt += 1) {
    const response = await request.post(url, { data });
    if (response.status() !== 422 || !(await response.text()).includes('recalculated')) return void (await ok(response, what));
    await new Promise((resolve) => setTimeout(resolve, 2_000));
  }
  throw new Error(`${what}: still being recalculated`);
}

/** February and March are submitted and returned, each with its own reason; January is submitted and waits. */
async function arrange(request: APIRequestContext, yearly: boolean): Promise<{ documentId: number; year: number }> {
  const year = new Date().getUTCFullYear() - 1;
  const stamp = `${yearly ? 'Y' : 'M'}${String(Date.now())}${randomBytes(2).toString('hex')}`;
  const template = await ok<{ templateId: number }>(await request.post('/api/v1/templates', { data: { code: `E2ERR${stamp}`, nameL10n: { en: `E2E returned ${stamp}` } } }), 'template');
  const version = await ok<{ versionId: number }>(await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }), 'version');
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  if (yearly) await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'layout');
  await ok(await request.put(`${base}/sheets/S1`, { data: { nameL10n: { en: 'Pumps' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
  const table = await ok<{ id: number }>(
    await request.put(`${base}/sheets/S1/tables/T1`, { data: { nameL10n: { en: 'Hours' }, ordinal: 0, layoutKind: yearly ? 'MonthsInColumns' : 'Static', rowMode: 'Dynamic', maxDynamicRows: 20 } }),
    'table');
  const column = (ordinal: number, header: string, dataType: string, month: number | null): Record<string, unknown> => ({
    headerL10n: { en: header }, ordinal, dataType, isRequired: false, isReadOnly: false, isHidden: false, precision: dataType === 'Decimal' ? 18 : null,
    scale: dataType === 'Decimal' ? 2 : null, defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null,
    ...(month === null ? {} : { isMonthColumn: true, monthNumber: month }),
  });
  await ok(await request.put(`${base}/tables/${String(table.id)}/columns/NAME`, { data: column(0, 'Name', 'String', null) }), 'column');
  if (yearly) for (let m = 1; m <= 12; m += 1) await ok(await request.put(`${base}/tables/${String(table.id)}/columns/M${String(m).padStart(2, '0')}`, { data: column(m, `Month ${String(m)}`, 'Decimal', m) }), 'column');
  else await ok(await request.put(`${base}/tables/${String(table.id)}/columns/VAL`, { data: column(1, 'Value', 'Decimal', null) }), 'column');
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: reason of a returned month' } }), 'publish');
  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', { data: { code: `E2ERRP${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 } }), 'policy');
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: { documentAccessMode: 'Legacy', code: `E2ERRPrj${stamp}`, nameL10n: { en: `E2E returned ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC', templateVersionId: version.versionId, periodPolicyId: policy.id, year },
    }), 'project');
  await ok(await request.put(`/api/v1/projects/${String(project.projectId)}/window`, { data: { offsetDays: 3600, reason: 'e2e: wide project window' } }), 'window');
  await ok(await request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'activation');
  const structure = await ok<{ sheets: { id: number }[] }>(await request.get(`${base}/structure`), 'structure');
  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', { data: { projectId: project.projectId, sheetDefIds: structure.sheets.map((s) => s.id), templateVersionId: version.versionId } }), 'document');
  const api = `/api/v1/documents/${String(document.documentId)}`;
  for (let m = 1; m <= 12; m += 1) await ok(await request.get(`${api}/tables?periodKey=${String(year * 100 + m)}`), 'tables');
  const sheetDefId = structure.sheets[0]?.id ?? 0;
  for (const m of [1, 2, 3]) await post(request, `${api}/submit`, { sheetDefId, periodKey: year * 100 + m }, `submit ${String(m)}`);
  for (const [m, reason] of [[2, 'February: the meter was replaced'], [3, 'March: the permit is missing']] as const) {
    await post(request, `${api}/approve`, { sheetDefId, periodKey: year * 100 + m, approved: false, reason }, `return ${String(m)}`);
  }

  return { documentId: document.documentId, year };
}

test('returnedReasonYearStrip: in a year document every returned month names its own reason and can be replied to', async ({ page }) => {
  await ok(await page.request.post('/api/v1/login/local', { data: Admin }), 'sign-in');
  const { documentId, year } = await arrange(page.request, true);
  const histories: string[] = [];
  page.on('request', (request) => { if (request.url().includes('/workflow/history')) histories.push(request.url()); });
  await page.setViewportSize({ width: 1366, height: 900 });
  await page.goto(`/documents/${String(documentId)}?periodKey=${String(year * 100 + 1)}`);
  const strip = page.getByTestId('document-month-strip');
  const month = (m: number) => strip.locator(`[data-action-month="${String(year * 100 + m)}"]`);
  const reason = page.getByTestId('document-banner-reason');
  await expect(month(2)).toBeVisible({ timeout: 60_000 });
  await expect(page.getByTestId('document-actions-pending')).toHaveCount(0, { timeout: 60_000 });
  await expect(month(2), 'the hint of the strip').toHaveAttribute('title', /the meter was replaced/, { timeout: 30_000 });
  await expect(month(3)).toHaveAttribute('title', /the permit is missing/);
  const before = histories.length;

  mkdirSync(Shots, { recursive: true });
  for (const [m, text] of [[2, 'the meter was replaced'], [3, 'the permit is missing']] as const) {
    await month(m).click();
    await expect(page.getByTestId('document-head-status')).toHaveAttribute('data-status', 'Rejected');
    await expect(reason).toContainText(text);
    await expect(page.getByTestId('document-head-reply')).toBeVisible();
    await page.screenshot({ path: `${Shots}/year-${String(m)}.png` });
  }
  await month(1).click();
  await expect(page.getByTestId('document-head-status')).toHaveAttribute('data-status', 'Submitted');
  await expect(reason).toHaveCount(0);
  expect(histories.length, `choosing a month asks the server for nothing: ${histories.join(' | ')}`).toBe(before);

  // A link that names the month (the list of returned sheets in My tasks).
  await page.goto(`/documents/${String(documentId)}?periodKey=${String(year * 100 + 3)}&sheet=S1&decide=${String(year * 100 + 3)}`);
  await expect(page.getByTestId('document-head-month')).toHaveAttribute('data-period-key', String(year * 100 + 3), { timeout: 60_000 });
  await expect(reason).toContainText('the permit is missing');
  await page.getByTestId('document-head-reply').click();
  await expect(page.locator('[data-chat-panel]')).toBeVisible({ timeout: 30_000 });
});

test('returnedReasonYearStrip: in a monthly document as well', async ({ page }) => {
  await ok(await page.request.post('/api/v1/login/local', { data: Admin }), 'sign-in');
  const { documentId, year } = await arrange(page.request, false);
  for (const [m, text] of [[2, 'the meter was replaced'], [3, 'the permit is missing']] as const) {
    await page.goto(`/documents/${String(documentId)}?periodKey=${String(year * 100 + m)}`);
    await expect(page.getByTestId('document-banner-reason')).toContainText(text, { timeout: 60_000 });
    await expect(page.getByTestId('document-head-reply')).toBeVisible();
  }
});

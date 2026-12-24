import { randomBytes } from 'node:crypto';
import { expect, test, type APIRequestContext, type APIResponse } from '@playwright/test';
import { waitsForRecalculation } from './calcIdle';
import { revealCalcPanels } from './notices';

/**
 * fx-approved-month-mark: January of a year document is changed while February, which takes its value over, is approved. February keeps its
 * number; the cell, the Issues panel and the document list say that it would be another one today - as a warning, never as a formula error.
 * ⛔ Without a stand the file FAILS (sign-in and API calls), it does not skip (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1000)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

async function post(request: APIRequestContext, url: string, data: unknown, what: string): Promise<void> {
  for (let attempt = 0; attempt < 60; attempt += 1) {
    const response = await request.post(url, { data });
    if (response.status() !== 422 || !waitsForRecalculation(await response.text())) return void (await ok(response, what));
    await new Promise((resolve) => setTimeout(resolve, 2_000));
  }
  throw new Error(`${what}: still being recalculated`);
}

interface Slice {
  rows: { rowKey: string; rowVersion: string; cells: Record<string, unknown> }[];
  calcErrors?: Record<string, { kind: string; errorCode: string; source: { columnCode: string } | null }> | null;
}

interface World {
  documentId: number;
  projectId: number;
  sheetDefId: number;
  tableInstanceId: number;
  rowKey: string;
  year: number;
}

/** M01 is typed, M02 = [M01]; February is approved with 5. */
async function arrange(request: APIRequestContext): Promise<World> {
  const year = new Date().getUTCFullYear() - 1;
  const stamp = `${String(Date.now())}${randomBytes(2).toString('hex')}`;
  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2EAM${stamp}`, nameL10n: { en: `E2E approved mark ${stamp}` } } }), 'template');
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }), 'version');
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'layout');
  await ok(await request.put(`${base}/sheets/S1`, { data: { nameL10n: { en: 'Pumps' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
  const table = await ok<{ id: number }>(
    await request.put(`${base}/sheets/S1/tables/T1`, { data: { nameL10n: { en: 'Hours' }, ordinal: 0, layoutKind: 'MonthsInColumns', rowMode: 'Dynamic', maxDynamicRows: 20 } }), 'table');
  for (let m = 1; m <= 12; m += 1) {
    await ok(
      await request.put(`${base}/tables/${String(table.id)}/columns/M${String(m).padStart(2, '0')}`, {
        data: {
          headerL10n: { en: `Month ${String(m)}` }, ordinal: m, dataType: m === 2 ? 'Formula' : 'Decimal', isRequired: false, isReadOnly: false, isHidden: false,
          precision: 18, scale: 2, defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null,
          isMonthColumn: true, monthNumber: m,
        },
      }), 'column');
  }
  const draft = await ok<{ sheets: { tables: { columns: { id: number; code: string }[] }[] }[] }>(await request.get(`${base}/structure`), 'draft');
  const february = draft.sheets[0]?.tables[0]?.columns.find((column) => column.code === 'M02')?.id ?? 0;
  await ok(await request.put(`${base}/tables/${String(table.id)}/formulas/column/${String(february)}`, { data: { dialect: 'Template', expression: '[M01]' } }), 'formula');
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: mark of an approved month' } }), 'publish');
  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', { data: { code: `E2EAMP${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 } }), 'policy');
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: { documentAccessMode: 'Legacy', code: `E2EAMPrj${stamp}`, nameL10n: { en: `E2E approved mark ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC', templateVersionId: version.versionId, periodPolicyId: policy.id, year },
    }), 'project');
  await ok(await request.put(`/api/v1/projects/${String(project.projectId)}/window`, { data: { offsetDays: 3600, reason: 'e2e: wide project window' } }), 'window');
  await ok(await request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'activation');
  const structure = await ok<{ sheets: { id: number }[] }>(await request.get(`${base}/structure`), 'structure');
  const sheetDefId = structure.sheets[0]?.id ?? 0;
  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', { data: { projectId: project.projectId, sheetDefIds: [sheetDefId], templateVersionId: version.versionId } }), 'document');
  const api = `/api/v1/documents/${String(document.documentId)}`;
  // The tables of a month are made when it is opened for the first time: without them February has nothing to calculate.
  for (let m = 2; m <= 12; m += 1) await ok(await request.get(`${api}/tables?periodKey=${String(year * 100 + m)}`), 'months');
  const tables = await ok<{ tableInstanceId: number }[]>(await request.get(`${api}/tables?periodKey=${String(year * 100 + 1)}`), 'tables');
  const tableInstanceId = tables[0]?.tableInstanceId ?? 0;
  await ok(await request.post(`${api}/rows`, { data: { tableInstanceId, rowKey: null } }), 'row');
  const slice = await ok<Slice>(await request.get(`${api}/tables/${String(tableInstanceId)}`), 'slice');
  const world: World = { documentId: document.documentId, projectId: project.projectId, sheetDefId, tableInstanceId, rowKey: slice.rows[0]?.rowKey ?? '', year };
  await typeJanuary(request, world, '5');
  await expect.poll(async () => (await februaryOf(request, world)).value, { timeout: 120_000, message: 'February takes January over' }).toBe(5);
  await post(request, `${api}/submit`, { sheetDefId, periodKey: year * 100 + 2 }, 'submit');
  await post(request, `${api}/approve`, { sheetDefId, periodKey: year * 100 + 2, approved: true, reason: null }, 'approve');

  return world;
}

async function sliceOf(request: APIRequestContext, world: World): Promise<Slice> {
  return ok<Slice>(await request.get(`/api/v1/documents/${String(world.documentId)}/tables/${String(world.tableInstanceId)}`), 'slice');
}

async function typeJanuary(request: APIRequestContext, world: World, value: string): Promise<void> {
  const row = (await sliceOf(request, world)).rows.find((candidate) => candidate.rowKey === world.rowKey);
  await ok(
    await request.patch(`/api/v1/documents/${String(world.documentId)}/cells`, {
      data: {
        tableInstanceId: world.tableInstanceId, periodKey: world.year * 100 + 1, origin: 'UserEdit',
        rows: [{ rowKey: world.rowKey, baseVersion: row?.rowVersion, cells: [{ columnCode: 'M01', value, isEmpty: false }] }],
      },
    }), 'January');
}

async function februaryOf(request: APIRequestContext, world: World): Promise<{ value: number; code: string | null }> {
  const slice = await sliceOf(request, world);
  const cell = slice.rows.find((candidate) => candidate.rowKey === world.rowKey)?.cells['M02'];

  return { value: cell === null || cell === undefined ? Number.NaN : Number(cell), code: slice.calcErrors?.[`${world.rowKey}:M02`]?.errorCode ?? null };
}

test('approvedMonthMark: an approved number that would be another one today says so, as a warning; it goes with the old value', async ({ page }, testInfo) => {
  await ok(await page.request.post('/api/v1/login/local', { data: Admin }), 'sign-in');
  const world = await arrange(page.request);
  expect(await februaryOf(page.request, world)).toEqual({ value: 5, code: null });

  await typeJanuary(page.request, world, '7');
  await expect.poll(async () => februaryOf(page.request, world), { timeout: 120_000, message: 'February keeps 5 and is marked' }).toEqual({ value: 5, code: '#APPROVED' });

  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto(`/documents/${String(world.documentId)}?periodKey=${String(world.year * 100 + 2)}`);
  await expect(page.locator('[data-calc-error="Blocked"]')).toHaveCount(1, { timeout: 60_000 });
  await revealCalcPanels(page);
  const item = page.locator('aside [data-issue-kind="calc"]').first();
  await expect(item).toHaveAttribute('data-severity', 'Warning', { timeout: 60_000 });
  await expect(item).toContainText('Approved numbers that would be different today');
  await expect(item).toContainText('someone who approves the sheet can reopen it');
  await expect(item).not.toContainText(/formula error|blocked/i);
  await testInfo.attach('approved-mark', { body: await page.screenshot(), contentType: 'image/png' });

  // The document list counts it as a warning, not as an error.
  const list = await ok<{ items: { id: number; errorCount: number | null; warningCount: number | null }[] }>(
    await page.request.get(`/api/v1/documents?projectId=${String(world.projectId)}&periodKey=${String(world.year * 100 + 2)}`), 'list');
  expect(list.items.find((document) => document.id === world.documentId)).toMatchObject({ errorCount: 0, warningCount: 1 });

  await typeJanuary(page.request, world, '5');
  await expect.poll(async () => februaryOf(page.request, world), { timeout: 120_000, message: 'the mark goes' }).toEqual({ value: 5, code: null });
});

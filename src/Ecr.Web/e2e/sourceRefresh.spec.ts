import { randomBytes } from 'node:crypto';
import { mkdirSync } from 'node:fs';
import { expect, test, type APIRequestContext, type APIResponse, type Page } from '@playwright/test';
import { waitsForRecalculation } from './calcIdle';

/**
 * fx-source-refresh-button-and-hold: the line about the newest values of the source takes no place of its own. A submitted sheet at 1366 and in
 * a narrow window: the table stays where it was while the values are read, when they did not come and when the line is gone; "Approve" says why it
 * waits on focus and on hover. The state of the refresh is given by the test (a stand has no source); the rest is real. Run:
 * `tools/e2e-stand.ps1 … -Grep sourceRefresh`, workflow `e2e-stand`.
 * ⛔ Without a stand the file FAILS, it does not skip (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });

const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const Shots = 'test-results/source-refresh';

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1000)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

/** A submission or a decision waits for the recalculation of what was just saved. */
async function post(request: APIRequestContext, url: string, data: unknown, what: string): Promise<void> {
  for (let attempt = 0; attempt < 60; attempt += 1) {
    const response = await request.post(url, { data });
    if (response.status() !== 422 || !waitsForRecalculation(await response.text())) return void (await ok(response, what));
    await new Promise((resolve) => setTimeout(resolve, 2_000));
  }
  throw new Error(`${what}: still being recalculated`);
}

interface World {
  readonly documentId: number;
  readonly sheetDefId: number;
  readonly year: number;
}

async function arrange(request: APIRequestContext): Promise<World> {
  const year = new Date().getUTCFullYear() - 1;
  const stamp = `${String(Date.now())}${randomBytes(2).toString('hex')}`;
  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2ESR${stamp}`, nameL10n: { en: `E2E source refresh ${stamp}` } } }), 'template');
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }), 'version');
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(await request.put(`${base}/sheets/WATER`, { data: { nameL10n: { en: 'Water' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
  const table = await ok<{ id: number }>(
    await request.put(`${base}/sheets/WATER/tables/METERS`, {
      data: { nameL10n: { en: 'Meters' }, ordinal: 0, layoutKind: 'Static', rowMode: 'Dynamic', maxDynamicRows: 20 },
    }), 'table');
  const column = (ordinal: number, header: string): Record<string, unknown> => ({
    headerL10n: { en: header }, ordinal, dataType: 'Decimal', isRequired: false, isReadOnly: false, isHidden: false, precision: 18, scale: 2,
    defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null,
  });
  const columnUrl = (code: string): string => `${base}/tables/${String(table.id)}/columns/${code}`;
  await ok(await request.put(columnUrl('VAL'), { data: column(0, 'Value') }), 'column');
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: newest values of the source' } }), 'publish');

  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', {
      data: { code: `E2ESRP${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 },
    }), 'policy');
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy', code: `E2ESRPrj${stamp}`, nameL10n: { en: `E2E source refresh ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
        templateVersionId: version.versionId, periodPolicyId: policy.id, year,
      },
    }), 'project');
  await ok(await request.put(`/api/v1/projects/${String(project.projectId)}/window`, { data: { offsetDays: 3600, reason: 'e2e: wide project window' } }), 'window');
  await ok(await request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'activation');
  const structure = await ok<{ sheets: { id: number }[] }>(await request.get(`${base}/structure`), 'structure');
  const sheetDefId = structure.sheets[0]?.id ?? 0;
  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', { data: { projectId: project.projectId, sheetDefIds: [sheetDefId], templateVersionId: version.versionId } }), 'document');
  const api = `/api/v1/documents/${String(document.documentId)}`;
  const tables = await ok<{ tableInstanceId: number }[]>(await request.get(`${api}/tables?periodKey=${String(year * 100 + 1)}`), 'tables');
  await ok(await request.post(`${api}/rows`, { data: { tableInstanceId: tables[0]?.tableInstanceId ?? 0, rowKey: 'METER_1' } }), 'row');
  await post(request, `${api}/submit`, { sheetDefId, periodKey: year * 100 + 1, acknowledgeWarnings: true }, 'submit');

  return { documentId: document.documentId, sheetDefId, year };
}

interface Refresh {
  readonly state: 'Reading' | 'Failed';
  readonly percent: number;
  readonly sources: string;
  readonly failedAt: string | null;
}

/** The calculation state of the server with this refresh in it. */
async function answerWith(page: Page, refresh: () => Refresh | null): Promise<void> {
  await page.route('**/calc-status?*', async (route) => {
    const response = await route.fetch();
    await route.fulfill({ response, json: { ...((await response.json()) as object), sourceRefresh: refresh() } });
  });
}

const tableTop = (page: Page): Promise<number> => page.locator('revo-grid').first().evaluate((grid) => grid.getBoundingClientRect().top);

for (const width of [1366, 1100]) {
  test(`sourceRefresh: the table stays in its place at ${String(width)}, and Approve says why it waits`, async ({ page }) => {
    await ok(await page.request.post('/api/v1/login/local', { data: Admin }), 'sign-in');
    const world = await arrange(page.request);
    mkdirSync(Shots, { recursive: true });
    await page.setViewportSize({ width, height: 900 });
    let refresh: Refresh | null = null;
    await answerWith(page, () => refresh);
    const open = async (): Promise<void> => {
      await page.goto(`/documents/${String(world.documentId)}?periodKey=${String(world.year * 100 + 1)}`);
      await expect(page.locator('revo-grid').first()).toBeVisible({ timeout: 60_000 });
      await expect(page.getByTestId('document-approve')).toBeVisible({ timeout: 60_000 });
    };

    await open();
    const top = await tableTop(page);
    const line = page.getByTestId('source-refresh-line');
    await expect(line).toHaveCount(0);

    refresh = { state: 'Reading', percent: 40, sources: 'Meters', failedAt: null };
    await open();
    await expect(line).toBeVisible();
    expect(await tableTop(page), 'the table while the values are read').toBe(top);
    const [lineBox, grid] = [await line.boundingBox(), await tableTop(page)];
    expect((lineBox?.y ?? 0) + (lineBox?.height ?? 0), 'the line is above the table').toBeLessThanOrEqual(grid);
    const approve = page.getByTestId('document-approve');
    await expect(approve).toHaveAttribute('aria-disabled', 'true');
    const reason = page.getByText('Wait until they are in the sheet and calculated', { exact: false });
    await approve.focus();
    await expect(reason.first()).toBeVisible();
    await page.keyboard.press('Escape');
    await approve.blur();
    await approve.hover();
    await expect(reason.first()).toBeVisible();
    await page.screenshot({ path: `${Shots}/reading-${String(width)}.png` });

    refresh = { state: 'Failed', percent: 0, sources: 'Meters', failedAt: new Date().toISOString() };
    // Nothing is reloaded by the person: the page asks for the state itself, and when the refresh has ended, for the table on the screen.
    const table = page.waitForRequest((r) => r.method() === 'GET' && /\/api\/v1\/documents\/\d+\/tables\/\d+\/(compact|rows)/.test(r.url()), { timeout: 30_000 });
    await expect(line).toHaveAttribute('data-state', 'Failed', { timeout: 30_000 });
    await table;
    await expect(line).toContainText('Meters');
    expect(await tableTop(page), 'the table when the values did not come').toBe(top);
    await expect(approve).not.toHaveAttribute('aria-disabled', 'true');
    await page.screenshot({ path: `${Shots}/failed-${String(width)}.png` });

    // The item in "More": this document has no source, and it says so.
    await page.getByTestId('document-more').click();
    const item = page.getByTestId('document-source-refresh');
    await expect(item).toContainText('No source is connected');
    await expect(item).toHaveAttribute('aria-disabled', 'true');
    await page.screenshot({ path: `${Shots}/menu-${String(width)}.png` });
  });
}

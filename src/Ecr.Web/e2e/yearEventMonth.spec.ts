import { randomBytes } from 'node:crypto';
import { mkdirSync } from 'node:fs';
import { expect, test, type APIRequestContext, type APIResponse, type Page } from '@playwright/test';
import { removeDataSource } from './dataSourceCleanup';

/**
 * F337: a table that source events are written into has other rows in every month of a year document. The page showed those of January whichever
 * month was chosen, and the file held them without a word about the rest. Run: workflow `e2e-stand` with `grep=yearEventMonth`.
 *
 * The document, the connection and the paused event map are the test's own; the rows stand in for events the sync has written.
 * ⛔ Without a stand the file FAILS, it does not skip (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });

const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const Shots = 'test-results/year-event-month';

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1000)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

interface World {
  readonly documentId: number;
  readonly year: number;
  readonly dataSourceId: number;
  readonly mapId: number;
}

interface TableOfDocument {
  readonly tableCode: string;
  readonly tableInstanceId: number;
  readonly monthInstances?: { readonly periodKey: number; readonly tableInstanceId: number }[] | null;
}

/** Volume of the event of a month, as the grid shows it. */
const volumeOf = (month: number): string => `${String(month)}7.25`;

async function arrange(request: APIRequestContext): Promise<World> {
  const year = new Date().getUTCFullYear() - 1;
  const stamp = `${String(Date.now())}${randomBytes(2).toString('hex')}`;
  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2EYE${stamp}`, nameL10n: { en: `E2E year events ${stamp}` } } }), 'template');
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }), 'version');
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'layout');
  await ok(await request.put(`${base}/sheets/PLANT`, { data: { nameL10n: { en: 'Plant' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
  const ids = new Map<string, number>();
  for (const [ordinal, code] of ['EVENTS', 'NOTES'].entries()) {
    const table = await ok<{ id: number }>(
      await request.put(`${base}/sheets/PLANT/tables/${code}`, {
        data: { nameL10n: { en: code === 'EVENTS' ? 'Plant events' : 'Plant notes' }, ordinal, layoutKind: 'Static', rowMode: 'Dynamic', maxDynamicRows: 20 },
      }), 'table');
    ids.set(code, table.id);
    for (const [at, [column, dataType]] of (code === 'EVENTS' ? [['STARTED', 'Date'], ['ENDED', 'Date'], ['VOL', 'Decimal']] : [['VOL', 'Decimal']]).entries()) {
      await ok(await request.put(`${base}/tables/${String(table.id)}/columns/${column ?? ''}`, {
        data: {
          headerL10n: { en: column }, ordinal: at, dataType, isRequired: false, isReadOnly: false, isHidden: false,
          precision: dataType === 'Decimal' ? 18 : null, scale: dataType === 'Decimal' ? 2 : null, defaultValue: null, displayFormat: null,
          lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null,
        },
      }), 'column');
    }
  }
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: events by month' } }), 'publish');

  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', {
      data: { code: `E2EYEP${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 },
    }), 'policy');
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy', code: `E2EYEPrj${stamp}`, nameL10n: { en: `E2E year events ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
        templateVersionId: version.versionId, periodPolicyId: policy.id, year,
      },
    }), 'project');
  await ok(await request.put(`/api/v1/projects/${String(project.projectId)}/window`, { data: { offsetDays: 3600, reason: 'e2e: wide project window' } }), 'window');
  await ok(await request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'activation');
  const structure = await ok<{ sheets: { id: number; tables: { id: number; columns: { id: number; code: string }[] }[] }[] }>(
    await request.get(`${base}/structure`), 'structure');
  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', {
      data: { projectId: project.projectId, sheetDefIds: [structure.sheets[0]?.id ?? 0], templateVersionId: version.versionId },
    }), 'document');

  const source = await ok<{ id: number }>(
    await request.post('/api/v1/data-sources', {
      data: { code: `E2E_YE_${stamp}`, nameL10n: { en: 'E2E year events' }, transport: 'PiWebApi', endpoint: 'https://pi.e2e.invalid/piwebapi', catalog: 'E2E_AF', maxParallel: 1 },
    }), 'connection');
  const entity = await ok<{ id: number }>(
    await request.post('/api/v1/sources', { data: { dataSourceId: source.id, code: `E2EPlantEvent${stamp}`, displayName: null, entityPath: null, sourceKind: 'External' } }), 'entity');
  const columns = structure.sheets[0]?.tables.find((table) => table.id === ids.get('EVENTS'))?.columns ?? [];
  const field = (code: string, sourceAttribute: string): Record<string, unknown> => ({
    targetColumnDefId: columns.find((column) => column.code === code)?.id, sourceAttribute, attributeScope: 'Event', valueKind: 'Direct',
  });
  const fields = [field('STARTED', '$start'), field('ENDED', '$end')];
  const map = await ok<{ id: number }>(
    await request.post('/api/v1/source-event-maps', {
      data: { sourceEntityId: entity.id, documentId: document.documentId, tableDefId: ids.get('EVENTS'), volumeMode: 'None', fields },
    }), 'event map');
  // Paused: nothing is read from the made-up address, and the rows below stay as they are.
  await ok(await request.put(`/api/v1/source-event-maps/${String(map.id)}`, { data: { volumeMode: 'None', isActive: false, fields } }), 'pause of the map');

  const api = `/api/v1/documents/${String(document.documentId)}`;
  for (const month of [1, 3]) {
    const tables = await ok<TableOfDocument[]>(await request.get(`${api}/tables?periodKey=${String(year * 100 + month)}`), 'tables');
    const events = tables.find((table) => table.tableCode === 'EVENTS');
    expect(events?.monthInstances, 'the table of events is marked').toBeInstanceOf(Array);
    expect(tables.find((table) => table.tableCode === 'NOTES')?.monthInstances ?? null, 'a table filled in by hand is not').toBeNull();
    await ok(await request.post(`${api}/rows`, { data: { tableInstanceId: events?.tableInstanceId, rowKey: `EVENT_${String(month)}` } }), `event of month ${String(month)}`);
    // The grid does not show the key of a row: the volume tells the events apart (`volumeOf`).
    const slice = await ok<{ rows: { rowKey: string; rowVersion: string }[] }>(
      await request.get(`${api}/tables/${String(events?.tableInstanceId)}?periodKey=${String(year * 100 + month)}`), 'slice');
    await ok(await request.patch(`${api}/cells`, {
      data: {
        tableInstanceId: events?.tableInstanceId, periodKey: year * 100 + month, origin: 'UserEdit',
        rows: slice.rows.map((one) => ({ rowKey: one.rowKey, baseVersion: one.rowVersion, cells: [{ columnCode: 'VOL', value: Number(volumeOf(month)) }] })),
      },
    }), `volume of month ${String(month)}`);
  }

  return { documentId: document.documentId, year, dataSourceId: source.id, mapId: map.id };
}

async function exportJson(page: Page, world: World): Promise<Buffer> {
  const token = (await page.context().cookies()).find((cookie) => cookie.name === 'XSRF-TOKEN')?.value;
  const started = await ok<{ jobId: string }>(
    await page.request.post(`/api/v1/documents/${String(world.documentId)}/export`, {
      data: { includeFormulas: false, includeStyles: false, language: 'en', periodKey: world.year * 100 + 1, format: 'json' },
      headers: token === undefined ? {} : { 'X-XSRF-TOKEN': decodeURIComponent(token) },
    }), 'export');
  let url = '';
  await expect.poll(async () => {
    const job = await ok<{ state?: string; resultUrl?: string }>(await page.request.get(`/api/v1/jobs/${encodeURIComponent(started.jobId)}`), 'export job');
    url = job.resultUrl ?? '';
    return job.state;
  }, { timeout: 120_000 }).toBe('Succeeded');

  return (await page.request.get(url)).body();
}

test('yearEventMonth: the table of events goes with the month of the page and names it, the file has every month', async ({ page }) => {
  await ok(await page.request.post('/api/v1/login/local', { data: Admin }), 'sign-in');
  const world = await arrange(page.request);
  try {
    mkdirSync(Shots, { recursive: true });
    await page.setViewportSize({ width: 1366, height: 900 });
    const key = (month: number): string => String(world.year * 100 + month);
    const named = page.locator('[data-table-slot][data-table-selected="true"] [data-table-month]');
    const strip = page.getByTestId('document-month-strip');
    const row = (month: number) => page.locator('revo-grid').getByText(volumeOf(month), { exact: true }).first();

    // The link names March: its event, not that of January.
    await page.goto(`/documents/${String(world.documentId)}?periodKey=${key(3)}&table=EVENTS`);
    await expect(strip, 'a sheet without month columns has the months of its events').toBeVisible({ timeout: 60_000 });
    await expect(named).toHaveAttribute('data-table-month', key(3), { timeout: 60_000 });
    await expect(named).toContainText(`March ${String(world.year)}`);
    await expect(row(3)).toBeVisible({ timeout: 60_000 });
    await expect(row(1)).toHaveCount(0);
    await page.screenshot({ path: `${Shots}/march.png` });

    await strip.locator(`[data-action-month="${key(1)}"]`).click();
    await expect(named).toHaveAttribute('data-table-month', key(1), { timeout: 30_000 });
    await expect(row(1)).toBeVisible({ timeout: 30_000 });
    await page.screenshot({ path: `${Shots}/january.png` });

    // A month without events says which one it is.
    await strip.locator(`[data-action-month="${key(6)}"]`).click();
    await expect(named).toHaveAttribute('data-table-month', key(6), { timeout: 30_000 });
    await expect(row(1)).toHaveCount(0);

    const file = JSON.parse((await exportJson(page, world)).toString('utf8')) as { tables: { table: string; periodKey?: number; rows: { rowKey: string }[] }[] };
    expect(file.tables.filter((table) => table.table === 'EVENTS').map((table) => [table.periodKey, table.rows.map((one) => one.rowKey)])).toEqual([
      [world.year * 100 + 1, ['EVENT_1']],
      [world.year * 100 + 3, ['EVENT_3']],
    ]);
  } finally {
    await page.request.delete(`/api/v1/source-event-maps/${String(world.mapId)}`);
    await removeDataSource(page.request, world.dataSourceId);
  }
});

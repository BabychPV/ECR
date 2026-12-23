import { expect, test, type APIResponse, type Page } from '@playwright/test';
import { signIn } from './rowColor';

/**
 * A table with a balance row and a required column on the live stand: Total adds the ordinary rows only, and a cleared required
 * cell says which cell it is, that nothing was lost, and gives the saved value back with one click.
 *
 * The world is its own (template, project, document through the API), so the case doesn't depend on the data of the stand.
 */
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

/** The ordinary rows give 60; the balance row holds that sum already, so adding every row would give 120. */
const Rows = [
  { key: 'R1', label: 'Unit 1', kind: 'Item', value: 10 },
  { key: 'R2', label: 'Unit 2', kind: 'Item', value: 20 },
  { key: 'R3', label: 'Unit 3', kind: 'Item', value: 30 },
  { key: 'B1', label: 'Balance of the units', kind: 'Balance', value: 60 },
] as const;

interface Slice {
  readonly tableInstanceId: number;
  readonly periodKey: number;
  readonly rows: readonly { rowKey: string; rowVersion: string; cells: Record<string, unknown> }[];
}

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

/** What the case has made so far; filled in as it goes, so a case that stops halfway is cleaned up too. */
interface Made {
  versionId: number;
  projectId: number;
  projectCode: string;
}

/** The project goes with its document and data. A published version can't be deleted, so it is taken out of use. */
async function removeWhatCanBeRemoved(page: Page, made: Made, run: string): Promise<void> {
  const problems: string[] = [];
  const check = async (what: string, response: APIResponse): Promise<void> => {
    if (!response.ok()) problems.push(`${what}: ${String(response.status())} ${(await response.text()).slice(0, 500)}`);
  };
  const reason = `e2e: end of run ${run}`;
  if (made.projectId !== 0) {
    await check('project', await page.request.post(`/api/v1/projects/${String(made.projectId)}/purge`, { data: { code: made.projectCode, reason } }));
  }
  if (made.versionId !== 0) {
    await check('version', await page.request.post(`/api/v1/template-versions/${String(made.versionId)}/deprecate`, { data: { reason } }));
  }
  // Soft: a problem here fails the case, but doesn't hide why it stopped.
  expect.soft(problems, 'cleanup').toEqual([]);
}

async function createDocument(page: Page, made: Made, run: string): Promise<{ documentId: number; periodKey: number; tableInstanceId: number }> {
  const api = page.request;
  const template = await ok<{ templateId: number }>(
    await api.post('/api/v1/templates', { data: { code: `E2ETotal${run}`, nameL10n: { en: `E2E total ${run}` } } }), 'template');
  const version = await ok<{ versionId: number }>(
    await api.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }), 'version');
  made.versionId = version.versionId;
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(await api.put(`${base}/sheets/S1`, { data: { nameL10n: { en: 'Sheet 1' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
  const table = await ok<{ id: number }>(
    await api.put(`${base}/sheets/S1/tables/T1`, {
      data: { nameL10n: { en: 'Balance of units' }, ordinal: 0, layoutKind: 'PerPeriodInstance', rowMode: 'Fixed', maxDynamicRows: null },
    }), 'table');
  await ok(
    await api.put(`${base}/tables/${String(table.id)}/columns/VOLUME`, {
      data: {
        headerL10n: { en: 'VOLUME' }, ordinal: 0, dataType: 'Decimal', isRequired: true, isReadOnly: false, isHidden: false, precision: 18, scale: 4,
        defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null,
      },
    }), 'column');
  // A template with a required column is published only when a rule or a formula covers it.
  await ok(
    await api.put(`${base}/tables/${String(table.id)}/validation-rules/VOLUME_NOT_NEGATIVE`, {
      data: { columnDefId: null, expression: '[VOLUME] >= 0', isActive: true, messageL10n: { en: 'Volume must not be negative' }, scope: 1, severity: 'Warning' },
    }), 'rule');
  for (const [index, row] of Rows.entries()) {
    await ok(
      await api.put(`${base}/tables/${String(table.id)}/rows/${row.key}`, {
        data: { labelL10n: { en: row.label }, ordinal: index + 1, rowKind: row.kind, parentRowKey: null, isReadOnly: false },
      }), `row ${row.key}`);
  }
  await ok(await api.post(`${base}/publish`, { data: { reason: 'e2e: total and required' } }), 'publish');

  const policies = await ok<{ id: number; code: string }[]>(await api.get('/api/v1/projects/period-policies'), 'period policies');
  const project = await ok<{ projectId: number }>(
    await api.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy', code: made.projectCode, nameL10n: { en: `E2E total project ${run}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
        templateVersionId: version.versionId, periodPolicyId: (policies.find((one) => one.code === 'ECR-Standard') ?? policies[0])?.id, year: new Date().getUTCFullYear(),
      },
    }), 'project');
  made.projectId = project.projectId;
  await ok(await api.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'activation');
  const structure = await ok<{ sheets: { id: number }[] }>(await api.get(`${base}/structure`), 'structure');
  const { documentId } = await ok<{ documentId: number }>(
    await api.post('/api/v1/documents', {
      data: { projectId: project.projectId, sheetDefIds: structure.sheets.map((sheet) => sheet.id), templateVersionId: version.versionId },
    }), 'document');
  const calendar = await ok<{ periods: { periodKey: number; state: string }[] }>(await api.get(`/api/v1/projects/${String(project.projectId)}/periods`), 'periods');
  const periodKey = calendar.periods.find((one) => one.state === 'Open')?.periodKey;
  if (periodKey === undefined) throw new Error('the new project has no open period');
  const tables = await ok<{ tableInstanceId: number }[]>(
    await api.get(`/api/v1/documents/${String(documentId)}/tables?periodKey=${String(periodKey)}`), 'tables');
  const tableInstanceId = tables[0]?.tableInstanceId;
  if (tableInstanceId === undefined) throw new Error('the new document has no table');

  return { documentId, periodKey, tableInstanceId };
}

const totalCell = (page: Page) => page.locator('.rgCell[data-grid-totals]').filter({ hasText: /\d/ });

const dataCell = (page: Page, rowIndex: number, text: RegExp) =>
  page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgrow="${String(rowIndex)}"]`).filter({ hasText: text });

test.describe('Total and a required cell of a table', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: no stand. Stand: tools/e2e-stand.ps1.');

  test('Total leaves out the balance row; a cleared required cell is named and its value comes back', async ({ page }, testInfo) => {
    test.setTimeout(240_000);
    const run = String(Date.now());
    const made: Made = { versionId: 0, projectId: 0, projectCode: `E2ETotalPrj${run}` };
    await signIn(page);
    try {
      const { documentId, periodKey, tableInstanceId } = await createDocument(page, made, run);
      const read = async (): Promise<Slice> =>
        ok<Slice>(await page.request.get(`/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}`), 'slice');

      const empty = await read();
      await ok(
        await page.request.patch(`/api/v1/documents/${String(documentId)}/cells`, {
          data: {
            tableInstanceId, periodKey, origin: 'UserEdit',
            rows: Rows.map((row) => ({
              rowKey: row.key, baseVersion: empty.rows.find((one) => one.rowKey === row.key)?.rowVersion ?? null,
              cells: [{ columnCode: 'VOLUME', value: String(row.value), isEmpty: false }],
            })),
          },
        }), 'values');

      await page.goto(`/documents/${String(documentId)}?periodKey=${String(periodKey)}`);
      await expect(dataCell(page, 0, /^\s*10([.,]0+)?\s*$/)).toBeVisible({ timeout: 60_000 });
      await expect(dataCell(page, 3, /^\s*60([.,]0+)?\s*$/)).toBeVisible();
      await expect(totalCell(page)).toHaveText(/^\s*60([.,]0+)?\s*$/, { timeout: 30_000 });
      await testInfo.attach('total', { body: await page.screenshot({ fullPage: true }), contentType: 'image/png' });

      // The person clears a required cell: the message names it, and the saved value is still there.
      await dataCell(page, 1, /^\s*20([.,]0+)?\s*$/).click();
      await page.waitForTimeout(200);
      await page.keyboard.press('Delete');
      // The document shows it in its common strip of messages, not inside the table.
      const message = page.getByRole('alert').filter({ hasText: 'The saved value was not removed' });
      await expect(message).toBeVisible({ timeout: 30_000 });
      await expect(message).toContainText('VOLUME');
      await expect(message).toContainText('Unit 2');
      await expect(message).toContainText('The saved value was not removed');
      await testInfo.attach('required-kept', { body: await page.screenshot({ fullPage: true }), contentType: 'image/png' });
      expect(Number((await read()).rows.find((row) => row.rowKey === 'R2')?.cells['VOLUME'])).toBe(20);

      await message.getByRole('button', { name: 'Restore the value' }).click();
      await expect(message).toHaveCount(0);
      await expect(dataCell(page, 1, /^\s*20([.,]0+)?\s*$/)).toBeVisible();
      await expect(totalCell(page)).toHaveText(/^\s*60([.,]0+)?\s*$/);
    } finally {
      await removeWhatCanBeRemoved(page, made, run);
    }
  });
});

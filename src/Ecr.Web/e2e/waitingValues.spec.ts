import { execFileSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type APIRequestContext, type APIResponse, type Locator, type Page } from '@playwright/test';
import { axeViolations } from './axeRule';

/**
 * fx-held-back-values: a number of a source that waits for an approved month is an issue of the document with two answers: reopen the
 * month, or leave the approved number. Run on a stand: `tools/e2e-stand.ps1 … -Grep waitingValues`, workflow `e2e-stand`.
 *
 * Two documents of templates without a common name: a yearly sheet (the number of the year stands in January, February holds it back) and
 * a sheet with a copy per month. Everything is made by the test through the API; the line itself is put by `tools/e2e/waiting-value.sql`
 * into the stand's temporary database, because only a collection writes it.
 * ⛔ Without a stand the file FAILS, it does not skip (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });

const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const Shots = 'test-results/waiting-values';
const Widths = [1366, 1600] as const;
const ReopenButton = /Return for edits|Reopen/i;

interface Layout {
  readonly name: string;
  readonly yearly: boolean;
  readonly sheet: string;
  readonly table: string;
  readonly column: string;
  readonly row: string;
}

const Layouts: readonly Layout[] = [
  { name: 'yearly sheet', yearly: true, sheet: 'NORMS', table: 'LIMITS', column: 'RATE', row: 'PUMP_1' },
  { name: 'copy per month', yearly: false, sheet: 'A7', table: 'Q_LIST', column: 'F03', row: 'X-20' },
];

interface World extends Layout {
  readonly documentId: number;
  readonly sheetDefId: number;
  /** Period and instance that keep the number. */
  readonly periodKey: number;
  readonly tableInstanceId: number;
  /** The approved month. */
  readonly approved: number;
}

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1000)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

/** A submission waits for the recalculation of what was just typed. */
async function post(request: APIRequestContext, url: string, data: unknown, what: string): Promise<void> {
  for (let attempt = 0; attempt < 60; attempt += 1) {
    const response = await request.post(url, { data });
    if (response.status() !== 422 || !(await response.text()).includes('recalculated')) return void (await ok(response, what));
    await new Promise((resolve) => setTimeout(resolve, 2_000));
  }
  throw new Error(`${what}: still being recalculated`);
}

function column(ordinal: number, header: string, month: number | null): Record<string, unknown> {
  return {
    headerL10n: { en: header }, ordinal, dataType: 'Decimal', isRequired: false, isReadOnly: false, isHidden: false, precision: 18, scale: 2,
    defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null,
    ...(month === null ? {} : { isMonthColumn: true, monthNumber: month }),
  };
}

async function arrange(request: APIRequestContext, layout: Layout): Promise<World> {
  const year = new Date().getUTCFullYear() - 1;
  const stamp = `${String(Date.now())}${randomBytes(2).toString('hex')}`;
  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2EWV${stamp}`, nameL10n: { en: `E2E waiting ${stamp}` } } }), 'template');
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }), 'version');
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  if (layout.yearly) await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'layout');
  await ok(
    await request.put(`${base}/sheets/${layout.sheet}`, {
      data: { nameL10n: { en: `Sheet ${layout.sheet}` }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null },
    }), 'sheet');
  const table = await ok<{ id: number }>(
    await request.put(`${base}/sheets/${layout.sheet}/tables/${layout.table}`, {
      data: { nameL10n: { en: `Table ${layout.table}` }, ordinal: 0, layoutKind: layout.yearly ? 'MonthsInColumns' : 'Static', rowMode: 'Dynamic', maxDynamicRows: 20 },
    }), 'table');
  const columnUrl = (code: string): string => `${base}/tables/${String(table.id)}/columns/${code}`;
  await ok(await request.put(columnUrl(layout.column), { data: column(0, `Column ${layout.column}`, null) }), 'column');
  for (let m = 1; layout.yearly && m <= 12; m += 1) {
    await ok(await request.put(columnUrl(`M${String(m).padStart(2, '0')}`), { data: column(m, `Month ${String(m)}`, m) }), 'month column');
  }
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: values that wait' } }), 'publish');

  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', {
      data: { code: `E2EWVP${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 },
    }), 'policy');
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy', code: `E2EWVPrj${stamp}`, nameL10n: { en: `E2E waiting ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
        templateVersionId: version.versionId, periodPolicyId: policy.id, year,
      },
    }), 'project');
  const projectUrl = `/api/v1/projects/${String(project.projectId)}`;
  await ok(await request.put(`${projectUrl}/window`, { data: { offsetDays: 3600, reason: 'e2e: wide project window' } }), 'window');
  await ok(await request.post(`${projectUrl}/activate`), 'activation');
  const structure = await ok<{ sheets: { id: number }[] }>(await request.get(`${base}/structure`), 'structure');
  const sheetDefId = structure.sheets[0]?.id ?? 0;
  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', { data: { projectId: project.projectId, sheetDefIds: [sheetDefId], templateVersionId: version.versionId } }), 'document');
  const api = `/api/v1/documents/${String(document.documentId)}`;

  const january = year * 100 + 1;
  const approved = layout.yearly ? january + 1 : january;
  let tableInstanceId = 0;
  for (const periodKey of [january + 1, january]) {
    const tables = await ok<{ tableInstanceId: number }[]>(await request.get(`${api}/tables?periodKey=${String(periodKey)}`), 'tables');
    tableInstanceId = tables[0]?.tableInstanceId ?? 0;
  }
  await ok(await request.post(`${api}/rows`, { data: { tableInstanceId, rowKey: layout.row } }), 'row');
  const slice = await ok<{ rows: { rowKey: string; rowVersion: string }[] }>(await request.get(`${api}/tables/${String(tableInstanceId)}`), 'slice');
  await ok(
    await request.patch(`${api}/cells`, {
      data: {
        tableInstanceId, periodKey: january, origin: 'UserEdit',
        rows: [{ rowKey: layout.row, baseVersion: slice.rows.find((r) => r.rowKey === layout.row)?.rowVersion, cells: [{ columnCode: layout.column, value: 3 }] }],
      },
    }), 'approved number');
  for (const periodKey of layout.yearly ? [january, approved] : [approved]) {
    await post(request, `${api}/submit`, { sheetDefId, periodKey, acknowledgeWarnings: true }, `submit ${String(periodKey)}`);
  }
  await post(request, `${api}/approve`, { sheetDefId, periodKey: approved, approved: true, reason: null }, 'approve');

  return { ...layout, documentId: document.documentId, sheetDefId, periodKey: january, tableInstanceId, approved };
}

/** The source has this number for the cell, and the approved month holds it back. */
function sourceBrings(world: World, value: string): void {
  const login = process.env['ECR_E2E_SQL_LOGIN'] ?? '';
  const script = path.resolve(process.cwd(), '..', '..', 'tools', 'e2e', 'waiting-value.sql');
  const variables: Readonly<Record<string, string | number>> = {
    DocumentId: world.documentId, TableInstanceId: world.tableInstanceId, PeriodKey: world.periodKey, SheetDefId: world.sheetDefId,
    BlockingPeriod: world.approved, Shared: String(world.yearly), RowKey: world.row, ColumnCode: world.column, Value: value,
  };
  try {
    execFileSync(
      'sqlcmd',
      ['-S', process.env['ECR_E2E_SQL_SERVER'] ?? '', ...(login === '' ? ['-E'] : ['-U', login]), '-C', '-b', '-d', process.env['ECR_E2E_SQL_DATABASE'] ?? '',
        '-i', script, '-v', ...Object.entries(variables).map(([name, given]) => `${name}=${String(given)}`)],
      { encoding: 'utf8', stdio: 'pipe' },
    );
  } catch (error) {
    const failure = error as { stdout?: string; stderr?: string };
    throw new Error(`waiting-value.sql: ${failure.stdout ?? ''} ${failure.stderr ?? ''}`);
  }
}

const lineOf = (page: Page): Locator => page.locator('.ecr-issue[data-issue-kind="waiting"]');
const numbersOf = (line: Locator): Locator => line.locator('[data-waiting-cell] td');

async function openIssues(page: Page, world: World): Promise<void> {
  await page.goto(`/documents/${String(world.documentId)}?periodKey=${String(world.periodKey)}&panel=issues`);
  await expect(page.locator('[data-inspector-issues-list]')).toBeVisible({ timeout: 60_000 });
  await expect(page.locator('revo-grid:visible').first()).toBeVisible({ timeout: 60_000 });
}

/** Both numbers and both answers fit the panel at both widths, and the panel is readable in both colour schemes. */
async function checkLook(page: Page, part: Locator, name: string): Promise<void> {
  mkdirSync(Shots, { recursive: true });
  for (const width of Widths) {
    await page.setViewportSize({ width, height: 900 });
    for (const scheme of ['light', 'dark'] as const) {
      await page.emulateMedia({ colorScheme: scheme });
      await expect(part).toBeVisible();
      await part.scrollIntoViewIfNeeded();
      await page.screenshot({ path: `${Shots}/${name}-${String(width)}-${scheme}.png` });
      const cut = await part.evaluate((node) => {
        const panel = node.closest('[data-inspector-issues-list]') ?? node;
        const edge = panel.getBoundingClientRect().right;
        return Array.from(node.querySelectorAll('td, th, button'))
          .filter((item) => item.getBoundingClientRect().right > edge + 0.5 || item.scrollWidth > item.clientWidth + 1)
          .map((item) => item.textContent);
      });
      expect(cut, `${name} ${String(width)} ${scheme}: does not fit`).toEqual([]);
      for (const rule of ['color-contrast', 'button-name', 'th-has-data-cells', 'td-headers-attr', 'aria-valid-attr-value']) {
        expect(await axeViolations(page, rule, '[data-inspector-issues-list]'), `${name} ${String(width)} ${scheme}: ${rule}`).toEqual([]);
      }
    }
  }
  await page.emulateMedia({ colorScheme: 'light' });
}

for (const layout of Layouts) {
  test(`waitingValues: ${layout.name} - leave as approved, the line returns, 409, reopen`, async ({ page }) => {
    await ok(await page.request.post('/api/v1/login/local', { data: Admin }), 'sign-in');
    const world = await arrange(page.request, layout);
    const line = lineOf(page);
    const numbers = numbersOf(line);
    const mark = page.locator('.ecr-cell-source-waits');
    const leave = line.locator('[data-waiting-leave]');
    const toggle = page.locator('[data-waiting-left-toggle]');

    // The line names both numbers and offers both answers; the cell and the month are marked.
    sourceBrings(world, '7.5');
    await page.setViewportSize({ width: 1366, height: 900 });
    await openIssues(page, world);
    await expect(line).toHaveCount(1);
    await expect(line).toHaveAttribute('data-waiting-periods', String(world.approved));
    await expect(numbers).toHaveText(['3.00', '7.50']);
    await expect(line.locator('[data-waiting-reopen]')).toBeVisible();
    await expect(mark).toHaveCount(1);
    await expect(mark).toHaveAttribute('title', /source has another value/i);
    if (world.yearly) {
      const month = page.getByTestId('document-month-strip').locator(`[data-action-month="${String(world.approved)}"]`);
      await expect(month.locator('[data-month-source-values="1"]')).toBeVisible();
      await expect(month).toHaveAttribute('aria-label', /Values of the source that wait: 1/);
    }
    await checkLook(page, line, `${layout.sheet}-line`);

    // The source has brought another number meanwhile: nothing is hidden, the person is told and sees the new one.
    sourceBrings(world, '8');
    const [refused] = await Promise.all([
      page.waitForResponse((r) => r.url().includes('/waiting-values/decision')),
      leave.click(),
    ]);
    expect(refused.status()).toBe(409);
    await expect(page.getByText(/The source has brought other values/).first()).toBeVisible();
    await expect(numbers).toHaveText(['3.00', '8.00'], { timeout: 30_000 });

    // Left as approved: no line and no marks, the approved number stays, the way back is at the end of the list, also after a reload.
    await leave.click();
    await expect(line).toHaveCount(0, { timeout: 30_000 });
    await expect(mark).toHaveCount(0);
    await openIssues(page, world);
    await expect(toggle).toBeVisible();
    await expect(line).toHaveCount(0);
    await toggle.click();
    const left = page.locator('[data-waiting-left-list]');
    await expect(numbersOf(left)).toHaveText(['3.00', '8.00']);
    await expect(left).toContainText(/Decided by/);
    await expect(left.locator('[data-waiting-left-value]')).toHaveCount(1);
    await expect(left.locator('[data-waiting-left-now]')).toBeVisible();
    await checkLook(page, left, `${layout.sheet}-left`);
    const history = await ok<{ action: string; reason: string | null }[]>(
      await page.request.get(`/api/v1/documents/${String(world.documentId)}/workflow/history?periodKey=${String(world.approved)}`), 'history');
    expect(history[0]).toMatchObject({ action: 'WaitingValuesDecided', reason: 'leftAsApproved=1' });

    // Taken back by hand, and by another number of the source.
    await left.locator('[data-waiting-take-back]').click();
    await expect(line).toHaveCount(1, { timeout: 30_000 });
    await leave.click();
    await expect(line).toHaveCount(0, { timeout: 30_000 });
    sourceBrings(world, '9');
    await openIssues(page, world);
    await expect(numbers).toHaveText(['3.00', '9.00']);

    // The other answer: the ordinary dialog of the reopening for exactly this month; then there is nothing left to decide.
    await line.locator('[data-waiting-reopen]').click();
    const dialog = page.getByRole('dialog');
    await dialog.getByRole('textbox').fill('e2e: the source has a newer number');
    const [reopened] = await Promise.all([
      page.waitForResponse((r) => r.request().method() === 'POST' && /\/documents\/\d+\/reopen$/.test(new URL(r.url()).pathname)),
      dialog.getByRole('button', { name: ReopenButton }).last().click(),
    ]);
    expect(reopened.status(), await reopened.text().catch(() => '')).toBeLessThan(300);
    expect(reopened.request().postDataJSON()).toMatchObject({ sheetDefId: world.sheetDefId, periodKey: world.approved });
    await expect(line).toHaveAttribute('data-waiting-state', 'BeingWritten', { timeout: 30_000 });
    await expect(page.locator('[data-issues-kind="waiting"]')).toHaveText('Values of the source');
    await expect(leave).toHaveCount(0);
    await expect(line.locator('[data-waiting-reopen]')).toHaveCount(0);
    await checkLook(page, line, `${layout.sheet}-writing`);
  });
}

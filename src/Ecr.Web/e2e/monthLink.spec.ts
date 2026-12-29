import { randomBytes } from 'node:crypto';
import { mkdirSync } from 'node:fs';
import { expect, test, type APIRequestContext, type APIResponse, type Page } from '@playwright/test';
import { waitsForRecalculation } from './calcIdle';

/**
 * fx-month-link-selects-month: a link to a month of a yearly document shows that month everywhere - strip, title, grid, decisions, address -
 * and never offers a decision about another one. Run: `tools/e2e-stand.ps1 … -Grep monthLink`, workflow `e2e-stand`.
 *
 * The document is the test's own. January, February and March are submitted and wait for a decision, so without a link the page offers the
 * oldest one, January: whoever follows a link to March must not find January's buttons.
 * ⛔ Without a stand the file FAILS, it does not skip (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });

const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const Shots = 'test-results/month-link';
const MonthNames = ['January', 'February', 'March', 'April'] as const;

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
  readonly projectId: number;
  readonly businessKey: string;
  readonly year: number;
}

/** `second` - a code of one more table of months on the sheet, with a row of its own. */
async function arrange(request: APIRequestContext, yearly: boolean, second?: string): Promise<World> {
  const year = new Date().getUTCFullYear() - 1;
  const stamp = `${String(Date.now())}${randomBytes(2).toString('hex')}`;
  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2EML${stamp}`, nameL10n: { en: `E2E month link ${stamp}` } } }), 'template');
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }), 'version');
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  if (yearly) await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'layout');
  await ok(await request.put(`${base}/sheets/WATER`, { data: { nameL10n: { en: 'Water' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
  const table = await ok<{ id: number }>(
    await request.put(`${base}/sheets/WATER/tables/METERS`, {
      data: { nameL10n: { en: 'Meters' }, ordinal: 0, layoutKind: yearly ? 'MonthsInColumns' : 'Static', rowMode: 'Dynamic', maxDynamicRows: 20 },
    }), 'table');
  const column = (ordinal: number, header: string, month: number | null): Record<string, unknown> => ({
    headerL10n: { en: header }, ordinal, dataType: 'Decimal', isRequired: false, isReadOnly: false, isHidden: false, precision: 18, scale: 2,
    defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null,
    ...(month === null ? {} : { isMonthColumn: true, monthNumber: month }),
  });
  const columnUrl = (code: string): string => `${base}/tables/${String(table.id)}/columns/${code}`;
  if (!yearly) await ok(await request.put(columnUrl('VAL'), { data: column(0, 'Value', null) }), 'column');
  for (let m = 1; yearly && m <= 12; m += 1) await ok(await request.put(columnUrl(`M${String(m).padStart(2, '0')}`), { data: column(m, `Month ${String(m).padStart(2, '0')}`, m) }), 'month column');
  if (second !== undefined) {
    const more = await ok<{ id: number }>(
      await request.put(`${base}/sheets/WATER/tables/${second}`, {
        data: { nameL10n: { en: 'Pumps' }, ordinal: 1, layoutKind: 'MonthsInColumns', rowMode: 'Dynamic', maxDynamicRows: 20 },
      }), 'second table');
    for (let m = 1; m <= 12; m += 1) {
      const code = String(m).padStart(2, '0');
      await ok(await request.put(`${base}/tables/${String(more.id)}/columns/M${code}`, { data: column(m, `Pump ${code}`, m) }), 'column of the second table');
    }
  }
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: link to a month' } }), 'publish');

  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', {
      data: { code: `E2EMLP${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 },
    }), 'policy');
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy', code: `E2EMLPrj${stamp}`, nameL10n: { en: `E2E month link ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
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
  let instance = 0;
  let other = 0;
  for (let m = 12; m >= 1; m -= 1) {
    const tables = await ok<{ tableInstanceId: number; tableCode: string }[]>(await request.get(`${api}/tables?periodKey=${String(year * 100 + m)}`), 'tables');
    instance = tables.find((one) => one.tableCode === 'METERS')?.tableInstanceId ?? 0;
    other = tables.find((one) => one.tableCode === second)?.tableInstanceId ?? 0;
  }
  // One row: the grid has a cell of the month to go to.
  await ok(await request.post(`${api}/rows`, { data: { tableInstanceId: instance, rowKey: 'METER_1' } }), 'row');
  if (second !== undefined) await ok(await request.post(`${api}/rows`, { data: { tableInstanceId: other, rowKey: 'PUMP_1' } }), 'row of the second table');
  for (const m of [1, 2, 3]) await post(request, `${api}/submit`, { sheetDefId, periodKey: year * 100 + m, acknowledgeWarnings: true }, `submit ${String(m)}`);
  const card = await ok<{ businessKey: string }>(await request.get(`${api}?periodKey=${String(year * 100 + 1)}`), 'card');

  return { documentId: document.documentId, sheetDefId, projectId: project.projectId, businessKey: card.businessKey, year };
}

/** The month as every part of the page tells it. */
async function expectMonth(page: Page, world: World, month: number): Promise<void> {
  const key = String(world.year * 100 + month);
  const strip = page.getByTestId('document-month-strip');
  await expect(strip).toBeVisible({ timeout: 60_000 });
  await expect(page.getByTestId('document-actions-pending')).toHaveCount(0, { timeout: 60_000 });
  await expect(strip.locator('[aria-pressed="true"]'), 'strip').toHaveAttribute('data-action-month', key, { timeout: 30_000 });
  await expect(page.getByTestId('document-head-month'), 'title').toHaveAttribute('data-period-key', key);
  await expect(page, 'address').toHaveURL(new RegExp(`[?&]focusMonth=${String(month)}(&|$)`));
}

/** The dialog of the decision names the month and the request carries it; nothing is decided. */
async function expectApproveAsksAbout(page: Page, world: World, month: number): Promise<void> {
  await page.getByRole('button', { name: 'Approve', exact: true }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog).toContainText(`${MonthNames[month - 1] ?? ''} ${String(world.year)}`);
  await page.keyboard.press('Escape');
  await expect(dialog).toHaveCount(0);
}

test('monthLink: a yearly document opened by a link to a month stands on that month everywhere', async ({ page }) => {
  await ok(await page.request.post('/api/v1/login/local', { data: Admin }), 'sign-in');
  const world = await arrange(page.request, true);
  const open = (month: number): string => `/documents/${String(world.documentId)}?periodKey=${String(world.year * 100 + month)}`;
  mkdirSync(Shots, { recursive: true });
  await page.setViewportSize({ width: 1366, height: 900 });

  // March, though January and February wait as well.
  await page.goto(open(3));
  await expectMonth(page, world, 3);
  await expect(page.locator('revo-grid revogr-header .rgHeaderCell').filter({ hasText: 'Month 03' })).toBeInViewport({ timeout: 30_000 });
  await page.screenshot({ path: `${Shots}/link-march.png` });
  await expectApproveAsksAbout(page, world, 3);

  // Reloaded, and gone away and back: the same month.
  await page.reload();
  await expectMonth(page, world, 3);
  await page.goto('/');
  await page.goBack();
  await expectMonth(page, world, 3);

  // A month with nothing to decide has no buttons of another month.
  await page.goto(open(6));
  await expectMonth(page, world, 6);
  await expect(page.getByRole('button', { name: /^Approve(:|$)/ })).toHaveCount(0);
  await expect(page.getByRole('button', { name: /^Return for edits(:|$)/ })).toHaveCount(0);

  // Choosing a month in the strip is in the address at once and asks the server for nothing.
  const asked: string[] = [];
  page.on('request', (request) => { if (new URL(request.url()).pathname.startsWith('/api/')) asked.push(request.url()); });
  await page.waitForLoadState('networkidle');
  asked.length = 0;
  await page.getByTestId('document-month-strip').locator(`[data-action-month="${String(world.year * 100 + 2)}"]`).click();
  await expectMonth(page, world, 2);
  expect(asked.filter((url) => !/calc-status|\/live|jobs|notifications/.test(url)), 'requests of a click in the strip').toEqual([]);
  await expectApproveAsksAbout(page, world, 2);

  // The table goes with the strip: a month whose column is out of the window comes into it, and back.
  const header = (month: number) => page.locator('revo-grid revogr-header .rgHeaderCell').filter({ hasText: `Month ${String(month).padStart(2, '0')}` });
  const strip = (month: number) => page.getByTestId('document-month-strip').locator(`[data-action-month="${String(world.year * 100 + month)}"]`);
  await strip(12).click();
  await expectMonth(page, world, 12);
  await expect(header(12), 'the column of December').toBeInViewport({ ratio: 0.9, timeout: 15_000 });
  await expect(strip(12), 'the strip keeps the focus: a person goes on with the keys').toBeFocused();
  await page.screenshot({ path: `${Shots}/strip-december.png` });
  await strip(2).click();
  await expect(header(2), 'the column of February').toBeInViewport({ ratio: 0.9, timeout: 15_000 });

  // The mark of March in its column, while a month without decisions is shown.
  await strip(6).click();
  await expectMonth(page, world, 6);
  await header(3).getByRole('button').click();
  await expectMonth(page, world, 3);
  await strip(2).click();
  await expectMonth(page, world, 2);
  await page.reload();
  await expectMonth(page, world, 2);

  // The strip of the document list names January too, though it is also the anchor of the year: not "the default month".
  await post(page.request, `/api/v1/documents/${String(world.documentId)}/approve`,
    { sheetDefId: world.sheetDefId, periodKey: world.year * 100 + 1, approved: true, reason: null }, 'approve January');
  await page.goto(`/?projectId=${String(world.projectId)}&year=${String(world.year)}`);
  await page.locator(`[data-document-row="${world.businessKey}"] [data-month="${String(world.year * 100 + 1)}"]`).click();
  await expectMonth(page, world, 1);
  await expect(page.getByTestId('document-head-status')).toHaveAttribute('data-status', 'Approved');
  await page.screenshot({ path: `${Shots}/list-january.png` });
});

// Seen by a tester: title and strip said September, the table that came later stayed on its first columns, and the hint still named the month of the link.
test('monthLink: a month chosen in the strip while the table is still on its way: the table opens on it', async ({ page }) => {
  await ok(await page.request.post('/api/v1/login/local', { data: Admin }), 'sign-in');
  const world = await arrange(page.request, true);
  await page.setViewportSize({ width: 1366, height: 900 });
  let letGo: () => void = () => undefined;
  const chosen = new Promise<void>((resolve) => { letGo = resolve; });
  await page.route(/\/tables\/\d+(\/compact)?(\?|$)/, async (route) => {
    await chosen;
    await route.continue();
  });
  await page.goto(`/documents/${String(world.documentId)}?periodKey=${String(world.year * 100 + 2)}`);
  await expectMonth(page, world, 2);
  await expect(page.locator('[data-year-link-notice]')).toBeVisible();
  await page.getByTestId('document-month-strip').locator(`[data-action-month="${String(world.year * 100 + 12)}"]`).click();
  await expect(page.locator('revo-grid')).toHaveCount(0);
  letGo();

  const december = page.locator('revo-grid revogr-header .rgHeaderCell').filter({ hasText: 'Month 12' });
  await expect(december, 'the column of December').toBeInViewport({ ratio: 0.9, timeout: 60_000 });
  await page.waitForTimeout(2_000);
  await expect(december, 'and it stays there').toBeInViewport({ ratio: 0.9 });
  await expect(page.locator('[data-year-link-notice]')).toHaveCount(0);
});

// F338.3: the month is chosen while another table is shown; the table opened afterwards must not stand on its first columns.
test('monthLink: a table shown for the first time after a month was chosen opens on that month and takes no focus', async ({ page }) => {
  await ok(await page.request.post('/api/v1/login/local', { data: Admin }), 'sign-in');
  const world = await arrange(page.request, true, 'PUMPS');
  await page.setViewportSize({ width: 1366, height: 900 });
  await page.goto(`/documents/${String(world.documentId)}?periodKey=${String(world.year * 100 + 2)}&sheet=WATER&table=METERS`);
  await expectMonth(page, world, 2);
  const header = (text: string) => page.locator('revo-grid revogr-header .rgHeaderCell').filter({ hasText: text });
  await expect(header('Month 02')).toBeInViewport({ timeout: 60_000 });
  await page.getByTestId('document-month-strip').locator(`[data-action-month="${String(world.year * 100 + 12)}"]`).click();
  await expect(header('Month 12')).toBeInViewport({ ratio: 0.9, timeout: 15_000 });

  await page.locator('[data-tree-table]').filter({ hasText: 'Pumps' }).click();
  await expect(header('Pump 12'), 'the column of December in the second table').toBeInViewport({ ratio: 0.9, timeout: 60_000 });
  await page.waitForTimeout(2_000);
  await expect(header('Pump 12'), 'and it stays there').toBeInViewport({ ratio: 0.9 });
  await expectMonth(page, world, 12);
  expect(await page.evaluate(() => document.activeElement?.closest('revo-grid') === null), 'the focus is not taken into the table').toBe(true);
});

// The month names another period than the anchor of the year, and the layout is known only with the first answer about the document: the card and
// the tables of the month named are the two requests more than a link to the anchor asks (35 and 33; they were 36 and 34, by chance, while the texts of
// the interface were asked for twice when the settings came later than they). Opening without a month is no measure for this: it has a read of its own
// since C06 (`/opening`) and got cheaper by three.
test('monthLink: opening by a link to a month asks the card and the tables once more than opening by the anchor, nothing else', async ({ page }) => {
  await ok(await page.request.post('/api/v1/login/local', { data: Admin }), 'sign-in');
  const world = await arrange(page.request, true);
  let asked: string[] = [];
  // Every request with its query, its moment and what came back: a request asked twice has to be named, the number alone does not say which.
  let told: string[] = [];
  let from = 0;
  const inApi = (url: string): boolean => new URL(url).pathname.startsWith('/api/');
  page.on('request', (request) => {
    if (!inApi(request.url())) return;
    const { pathname, search } = new URL(request.url());
    asked.push(`${request.method()} ${pathname}`);
    told.push(`${request.method()} ${pathname}${search} at ${String(Date.now() - from)} ms`);
  });
  page.on('response', (response) => {
    if (inApi(response.url()) && response.status() >= 400) told.push(`${response.request().method()} ${new URL(response.url()).pathname} answered ${String(response.status())}`);
  });
  const details: string[][] = [];
  /** The requests that went more often than when the document was opened without a month. */
  const oftener = (all: readonly string[], base: readonly string[], list: readonly string[]): string => {
    const times = (urls: readonly string[], url: string): number => urls.filter((one) => one === url).length;
    const more = [...new Set(all)].filter((url) => times(all, url) > times(base, url));

    return list.filter((line) => more.some((url) => line.startsWith(`${url} `) || line.startsWith(`${url}?`))).join('\n    ');
  };
  const count = async (address: string): Promise<string[]> => {
    await page.goto('about:blank');
    asked = [];
    told = [];
    from = Date.now();
    await page.goto(address);
    await expect(page.getByTestId('document-head-month')).toBeVisible({ timeout: 60_000 });
    await expect(page.getByTestId('document-actions-pending')).toHaveCount(0, { timeout: 60_000 });
    await expect(page.locator('revo-grid revogr-header .rgHeaderCell').first()).toBeVisible({ timeout: 60_000 });
    await page.waitForLoadState('networkidle');
    details.push(told);

    return asked;
  };
  const base = `/documents/${String(world.documentId)}`;
  await count(base); // warm: the first opening of a session reads what later ones have
  const without = await count(base);
  const withMonth = await count(`${base}?periodKey=${String(world.year * 100 + 3)}&focusMonth=3`);
  const anchor = await count(`${base}?periodKey=${String(world.year * 100 + 1)}`);
  const numbers = `requests: no month ${String(without.length)}, link to March ${String(withMonth.length)}, anchor ${String(anchor.length)}`;
  const story = `${numbers}\n  oftener with the link than without a month:\n    ${oftener(withMonth, without, details[2] ?? [])}\n  oftener with the anchor:\n    ${oftener(anchor, without, details[3] ?? [])}`;
  test.info().annotations.push({ type: 'requests', description: numbers });
  console.log(story);
  expect(withMonth.length, story).toBeLessThanOrEqual(anchor.length + 2);
  expect(anchor.length, story).toBeLessThanOrEqual(without.length + 2);
});

test('monthLink: a document with a copy per month opens as before', async ({ page }) => {
  await ok(await page.request.post('/api/v1/login/local', { data: Admin }), 'sign-in');
  const world = await arrange(page.request, false);
  const key = String(world.year * 100 + 3);
  await page.goto(`/documents/${String(world.documentId)}?periodKey=${key}&focusMonth=3`);
  await expect(page.getByTestId('document-head-month')).toHaveAttribute('data-period-key', key, { timeout: 60_000 });
  await expect(page).toHaveURL(new RegExp(`periodKey=${key}`));
  await expect(page, 'the month is the period itself').not.toHaveURL(/focusMonth/);
});

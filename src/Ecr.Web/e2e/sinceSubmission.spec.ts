import { randomBytes } from 'node:crypto';
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type APIRequestContext, type APIResponse, type Page } from '@playwright/test';
import { axeViolations } from './axeRule';
import { postWhenRecalcDone } from './calcIdle';

/**
 * fx-source-changed-cells-in-grid: on a submitted sheet the cells whose value isn't the submitted one any more have a frame; the line
 * above the table names the submitted value; their number stands in the header left of «Discussion» and takes no height from the table;
 * «Next changed cell» goes to them; a return takes the frames away. Run on a stand: workflow
 * `e2e-stand` with `grep=sinceSubmission`.
 *
 * ⚠ The document, the submission and the return are real. The answer with changed cells is given by the test, because only a collection
 * from a source changes a submitted sheet; what the server finds is proven by `CellsChangedSinceSubmissionApiTests`.
 */
test.describe.configure({ timeout: 300_000 });

const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const Shots = 'test-results/since-submission';
const Rows = ['UNIT_1', 'UNIT_2', 'UNIT_3'] as const;

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1000)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

/** A decision waits for the recalculation of what was just typed. */
async function post(request: APIRequestContext, url: string, data: unknown, what: string): Promise<void> {
  await ok(await postWhenRecalcDone(request, url, data, 120_000), what);
}

function column(ordinal: number, header: string, month: number): Record<string, unknown> {
  return {
    headerL10n: { en: header }, ordinal, dataType: 'Decimal', isRequired: false, isReadOnly: false, isHidden: false, precision: 18, scale: 2,
    defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null,
    isMonthColumn: true, monthNumber: month,
  };
}

async function arrange(request: APIRequestContext): Promise<{ readonly documentId: number; readonly january: number; readonly sheetDefId: number }> {
  const year = new Date().getUTCFullYear() - 1;
  const stamp = `${String(Date.now())}${randomBytes(2).toString('hex')}`;
  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2ESS${stamp}`, nameL10n: { en: `E2E changed cells ${stamp}` } } }), 'template');
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }), 'version');
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'layout');
  await ok(
    await request.put(`${base}/sheets/FLOWS`, { data: { nameL10n: { en: 'Flows' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
  const table = await ok<{ id: number }>(
    await request.put(`${base}/sheets/FLOWS/tables/UNITS`, {
      data: { nameL10n: { en: 'Units' }, ordinal: 0, layoutKind: 'MonthsInColumns', rowMode: 'Dynamic', maxDynamicRows: 20 },
    }), 'table');
  for (let m = 1; m <= 12; m += 1) {
    await ok(
      await request.put(`${base}/tables/${String(table.id)}/columns/M${String(m).padStart(2, '0')}`, { data: column(m, `Month ${String(m)}`, m) }), 'column');
  }
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: changed cells' } }), 'publish');

  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', {
      data: { code: `E2ESSP${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 },
    }), 'policy');
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy', code: `E2ESSPrj${stamp}`, nameL10n: { en: `E2E changed cells ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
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
  const tables = await ok<{ tableInstanceId: number }[]>(await request.get(`${api}/tables?periodKey=${String(january)}`), 'tables');
  const tableInstanceId = tables[0]?.tableInstanceId ?? 0;
  for (const rowKey of Rows) await ok(await request.post(`${api}/rows`, { data: { tableInstanceId, rowKey } }), 'row');
  const slice = await ok<{ rows: { rowKey: string; rowVersion: string }[] }>(await request.get(`${api}/tables/${String(tableInstanceId)}`), 'slice');
  await ok(
    await request.patch(`${api}/cells`, {
      data: {
        tableInstanceId, periodKey: january, origin: 'UserEdit',
        rows: Rows.map((rowKey, index) => ({
          rowKey, baseVersion: slice.rows.find((row) => row.rowKey === rowKey)?.rowVersion, cells: [{ columnCode: 'M01', value: 14.2 + index }],
        })),
      },
    }), 'numbers');
  await post(request, `${api}/submit`, { sheetDefId, periodKey: january, acknowledgeWarnings: true }, 'submit');

  return { documentId: document.documentId, january, sheetDefId };
}

/** The theme through the menu of the user: the server keeps the preference. */
async function setScheme(page: Page, scheme: 'light' | 'dark'): Promise<void> {
  const html = page.locator('html');
  const menu = page.getByRole('button', { name: new RegExp(Admin.userName, 'i') }).first();
  await expect(menu).toBeVisible({ timeout: 30_000 });
  if ((await html.getAttribute('data-mantine-color-scheme')) !== scheme) {
    await menu.click();
    await page.getByText(scheme === 'dark' ? 'Dark' : 'Light', { exact: true }).first().click();
    await page.keyboard.press('Escape');
  }
  await expect(html).toHaveAttribute('data-mantine-color-scheme', scheme, { timeout: 15_000 });
}

const framed = (page: Page) => page.locator('[data-since-submission="true"]');

test('changed cells of a submitted sheet: frame, submitted value, next, and nothing after the return', async ({ page }) => {
  mkdirSync(Shots, { recursive: true });
  const login = await page.request.post('/api/v1/login/local', { data: Admin });
  expect(login.ok()).toBe(true);
  const world = await arrange(page.request);
  const api = `/api/v1/documents/${String(world.documentId)}`;
  const url = `${api}/sheets/${String(world.sheetDefId)}/cells-changed-since-submission`;

  // The real answer: nothing has come since the submission.
  const real = await ok<{ cells: unknown[]; moreCells: boolean; resultsNotCompared: number }>(
    await page.request.get(`${url}?periodKey=${String(world.january)}`), 'changed cells');
  expect(real).toEqual({ cells: [], moreCells: false, resultsNotCompared: 0 });

  const cell = (rowKey: string, submittedValue: string | null) => ({
    periodKey: world.january, tableCode: 'UNITS', rowKey, columnCode: 'M01', submittedValue, changedAt: '2026-01-15T08:00:00Z', source: 'SRC-A', isResult: false,
  });
  let changed = false;
  let more = false;
  await page.route((target) => target.pathname === url, (route) =>
    route.fulfill({
      json: changed
        ? {
            cells: [cell('UNIT_1', '12.4000000000000000'), cell('UNIT_3', null), ...(more ? Array.from({ length: 48 }, (_, n) => cell(`GONE_${String(n)}`, '1')) : [])],
            moreCells: more,
            resultsNotCompared: 0,
          }
        : real,
    }));

  const button = page.getByTestId('since-submission-button');
  const popover = page.getByTestId('since-submission-popover');
  const grid = page.locator('revo-grid').first();
  const top = async (): Promise<number> => (await grid.boundingBox())?.y ?? -1;
  const open = async (): Promise<void> => {
    await page.goto(`/documents/${String(world.documentId)}?periodKey=${String(world.january)}`);
    await expect(page.locator('[data-formula-bar]').first()).toBeVisible({ timeout: 60_000 });
    await expect(page.locator('[data-discussion-trigger]')).toBeVisible({ timeout: 30_000 });
  };

  for (const [width, scheme] of [[1366, 'light'], [1600, 'light'], [1366, 'dark'], [1600, 'dark']] as const) {
    await page.setViewportSize({ width, height: 900 });
    changed = false;
    const answered = page.waitForResponse((response) => new URL(response.url()).pathname === url);
    await open();
    await setScheme(page, scheme);
    await answered;
    await expect(button).toHaveCount(0);
    const without = await top();
    await page.screenshot({ path: path.join(Shots, `${String(width)}-${scheme}-nothing.png`) });

    changed = true;
    await open();
    await expect(framed(page)).toHaveCount(2, { timeout: 60_000 });
    // Painted, not only marked: the styles of the grid itself take the outline of a cell away.
    for (const cell of await framed(page).all()) {
      await expect(cell).toHaveCSS('outline-style', 'solid');
      await expect(cell).toHaveCSS('outline-width', '2px');
      await expect(cell).toHaveCSS('outline-color', scheme === 'dark' ? 'rgb(59, 201, 219)' : 'rgb(11, 114, 133)');
    }

    // The number is left of «Discussion», in its row and of its height; the table begins where it began without it.
    await expect(button).toHaveText('2');
    await expect(button).toHaveCSS('color', scheme === 'dark' ? 'rgb(59, 201, 219)' : 'rgb(11, 114, 133)');
    await expect(button).toHaveAttribute('aria-label', /^Changed since the submission: 2\./);
    await expect(page.getByTestId('notice-since-submission')).toHaveCount(0);
    await expect.poll(top, { message: 'the top of the table with the number and without it' }).toBe(without);
    const [own, discussion] = [await button.boundingBox(), await page.locator('[data-discussion-trigger]').boundingBox()];
    if (own === null || discussion === null) throw new Error('no box of the buttons');
    expect(own.x + own.width).toBeLessThanOrEqual(discussion.x);
    expect(own.height).toBe(discussion.height);
    expect(own.y).toBe(discussion.y);
    await page.screenshot({ path: path.join(Shots, `${String(width)}-${scheme}-closed.png`) });

    await button.focus();
    await page.keyboard.press('Enter');
    await expect(popover).toContainText('Changed since the submission: 2');
    await expect(popover).toHaveCSS('opacity', '1');
    expect(await axeViolations(page, 'color-contrast', '[data-testid="since-submission-popover"]')).toEqual([]);
    await page.screenshot({ path: path.join(Shots, `${String(width)}-${scheme}-open.png`) });
    await page.keyboard.press('Escape');
    await expect(popover).toBeHidden();
    await expect(button).toBeFocused();
    expect(await axeViolations(page, 'color-contrast', '.ecr-head-header-tools')).toEqual([]);

    await page.getByTestId('since-submission-next').first().click();
    await expect(page.locator('[data-formula-bar-submitted]')).toHaveText('Submitted: 12.40');
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth), 'no page scroll sideways').toBe(true);
    expect(await axeViolations(page, 'color-contrast', '.ecr-doc-work')).toEqual([]);
    await page.screenshot({ path: path.join(Shots, `${String(width)}-${scheme}-next.png`) });
  }

  await expect(framed(page).first()).toHaveAttribute('title', /Submitted: 12\.40/);

  // The arrow goes on to the next cell without the popover; «Details» opens the Messages tab.
  await page.getByTestId('since-submission-next').first().click();
  await expect(page.locator('[data-formula-bar-submitted]')).toHaveText('Submitted: empty');
  await button.click();
  await page.getByTestId('since-submission-popover-details').click();
  await expect(page.getByTestId('since-submission-details')).toContainText('Changed since the submission: 2');
  // Once more with the tab already open: the focus isn't lost, and closing the inspector brings it back to the button.
  const selectedTab = page.locator('aside.ecr-insp [role="tab"][aria-selected="true"]');
  await expect(selectedTab).toBeFocused();
  await button.click();
  await page.getByTestId('since-submission-popover-details').click();
  await expect(selectedTab).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(page.locator('aside.ecr-insp')).toHaveCount(0);
  await expect(button).toBeFocused();

  // Little room: a middle width with the inspector open. The month beside the state is never cut, whatever has to go for it.
  const month = page.getByTestId('document-head-month');
  const monthSeen = (): Promise<number> =>
    month.evaluate((element) => {
      const own = element.getBoundingClientRect();
      const row = (element.closest('.ecr-doc-status') as HTMLElement).getBoundingClientRect();
      const text = document.createRange();
      text.selectNodeContents(element);

      return Math.min(own.right, row.right) - Math.max(own.left, row.left) - text.getBoundingClientRect().width;
    });
  const middle = [1190, 1240, 1300];
  const tops = new Map<number, number>();
  changed = false;
  for (const width of middle) {
    await page.setViewportSize({ width, height: 900 });
    await open();
    await page.locator('[data-inspector-issues]').click();
    await expect(page.locator('aside.ecr-insp')).toBeVisible();
    await page.waitForTimeout(400);
    await expect(button).toHaveCount(0);
    tops.set(width, await top());
  }
  changed = true;
  for (const many of [false, true]) {
    more = many;
    for (const width of middle) {
      const where = `${String(width)} px, ${many ? '50+' : '2'}`;
      await page.setViewportSize({ width, height: 900 });
      await open();
      await page.locator('[data-inspector-issues]').click();
      await expect(page.locator('aside.ecr-insp')).toBeVisible();
      await expect(button).toBeVisible();
      await page.waitForTimeout(400);
      console.log(`[since] ${where}: fit ${String(await page.locator('.ecr-doc-left').getAttribute('data-fit'))}, month ${String(await monthSeen())}, top ${String(await top())}`);
      await page.screenshot({ path: path.join(Shots, `inspector-${String(width)}-${many ? 'more' : 'two'}.png`) });
      expect.soft(await monthSeen(), `${where}: the month is cut`).toBeGreaterThanOrEqual(-1);
      expect.soft(await top(), `${where}: the top of the table with the number and without it`).toBe(tops.get(width));
      const overlap = await page.evaluate(() => {
        const [status, tools] = ['document-status', 'document-head-tools'].map((id) => document.querySelector(`[data-testid="${id}"]`)?.getBoundingClientRect());
        return status !== undefined && tools !== undefined ? status.right - tools.left : 999;
      });
      expect.soft(overlap, `${where}: the state and the tools overlap`).toBeLessThanOrEqual(1);
      if (width !== 1190) continue;
      // The check sees a cut month: the longest month that still fits without the empty space of the actions is cut with it, even without the
      // name of the sheet (read before the row is measured again). The month of the document alone is too short here since the tools are icons.
      const cut = await month.evaluate((element) => {
        const longer = document.createTextNode('');
        element.append(longer);
        const style = document.createElement('style');
        style.textContent = '.ecr-doc-right, .ecr-doc-right > .ecr-doc-actions { min-width: 22rem !important }';
        document.head.append(style);
        const part = element.closest('.ecr-doc-left') as HTMLElement;
        const level = part.dataset['fit'];
        part.dataset['fit'] = '6';
        style.disabled = true;
        const fits = (): boolean => element.scrollWidth <= element.clientWidth;
        const whole = fits();
        while (fits() && longer.data.length < 200) longer.data += '0';
        longer.data = longer.data.slice(1);
        const least = fits();
        style.disabled = false;
        const missing = whole && least ? element.scrollWidth - element.clientWidth : -1;
        style.remove();
        longer.remove();
        part.dataset['fit'] = level;

        return missing;
      });
      expect.soft(cut, `${where}: with the empty space kept`).toBeGreaterThan(1);
    }
  }
  more = false;
  await page.setViewportSize({ width: 1366, height: 900 });

  // The full-screen table covers the header: the number stands in the bar of the table, and Esc closes the popover, not the table.
  await page.goto(`/documents/${String(world.documentId)}?periodKey=${String(world.january)}&full=1`);
  await expect(page.getByTestId('sheet-full-toggle')).toHaveAttribute('data-full', 'true', { timeout: 60_000 });
  await button.click();
  await expect(popover).toHaveCSS('opacity', '1');
  await page.screenshot({ path: path.join(Shots, 'full-open.png') });
  await page.keyboard.press('Escape');
  await expect(popover).toBeHidden();
  await expect(page.getByTestId('sheet-full-toggle')).toHaveAttribute('data-full', 'true');

  // A person without the discussion, and a narrow window.
  await page.route(/\/discussions\/summary/, (route) => route.fulfill({ status: 404, json: { status: 404, title: 'Not found' } }));
  for (const width of [1366, 700]) {
    await page.setViewportSize({ width, height: 900 });
    await page.goto(`/documents/${String(world.documentId)}?periodKey=${String(world.january)}`);
    await expect(button).toBeVisible({ timeout: 60_000 });
    await expect(page.locator('[data-discussion-trigger]')).toHaveCount(0);
    await button.click({ trial: true });
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth), 'no page scroll sideways').toBe(true);
    await page.screenshot({ path: path.join(Shots, `no-discussion-${String(width)}.png`) });
  }
  await page.setViewportSize({ width: 1600, height: 900 });

  await setScheme(page, 'light');

  // The sheet is returned: the frames go although the answer would still name them.
  await post(page.request, `${api}/approve`, { sheetDefId: world.sheetDefId, periodKey: world.january, approved: false, reason: 'e2e: once more' }, 'return');
  await page.reload();
  await expect(page.locator('[data-formula-bar]').first()).toBeVisible({ timeout: 60_000 });
  await expect(framed(page)).toHaveCount(0);
});

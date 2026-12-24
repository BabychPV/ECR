import { expect, test, type Page } from '@playwright/test';
import { axeViolations } from './axeRule';

/**
 * integ-table-filter-sort: filters and sorting in the REAL `DocumentGrid` in a browser (RevoGrid, real events).
 * No database stand needed (in-browser server, `DocumentGridGateStandPage`):
 * `ECR_E2E_OPTIONAL=1 npx playwright test e2e/tableQueryFilterSort.spec.ts`.
 * Path: query bar → filter "QTY not empty" → header sort → an edit that stops matching keeps the row
 * (stale indicator) → Refresh removes it → Clear all. Screenshots at 1366 and 1600 px; 0 requests per action.
 * AC-2: Ctrl+Shift+L / Esc, aria-sort, aria-live counter, axe in light and dark, bar geometry above the grid.
 */
const DocStand = '/_key-commit-gate/document';
const cell = (page: Page, col: number, row: number) =>
  page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="${String(col)}"][data-rgrow="${String(row)}"]`);
const codes = (page: Page) => page.locator('revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="0"]');

async function type(page: Page, row: number, value: string): Promise<void> {
  await cell(page, 1, row).click();
  await page.keyboard.type(value);
  await page.keyboard.press('Enter');
  await expect(cell(page, 1, row)).toHaveText(value);
}

/** Opens the stand and fills QTY of R2/R3/R4 (5, 9, 1); waits for the in-browser autosave by condition, not time. */
async function openWithValues(page: Page): Promise<void> {
  await page.goto(DocStand);
  await expect(cell(page, 1, 0)).toBeVisible({ timeout: 30_000 });
  await type(page, 1, '5'); // R2
  await type(page, 2, '9'); // R3
  await type(page, 3, '1'); // R4
  await expect.poll(() => page.evaluate(() => (window as unknown as { __standPatches?: unknown[] }).__standPatches?.length ?? 0)).toBeGreaterThanOrEqual(3);
}

async function filterNotEmpty(page: Page): Promise<void> {
  await page.locator('[data-grid-toolbar] [data-tq-add]').click();
  await page.locator('[data-tq-column="QTY"]').click();
  await page.locator('[data-tq-operator]').selectOption('notEmpty');
  await page.locator('[data-tq-apply]').click();
  await expect(codes(page)).toHaveCount(3);
}

for (const width of [1366, 1600]) {
  test(`tableQuery: filter, sort, an edit keeps the row, Refresh — ${String(width)} px`, async ({ page }, info) => {
    await page.setViewportSize({ width, height: 800 });
    const apiCalls: string[] = [];
    page.on('request', (request) => { if (request.url().includes('/api/')) apiCalls.push(`${request.method()} ${request.url()}`); });
    await openWithValues(page);

    const bar = page.locator('[data-table-query-bar]');
    await filterNotEmpty(page);
    await expect(bar.locator('[data-tq-count]')).toContainText('3');

    const before = apiCalls.length;
    // QTY header: a click sorts ascending (R4=1, R2=5, R3=9), another click — descending
    const header = page.locator('revo-grid .rgHeaderCell', { hasText: 'QTY' }).first();
    await header.click();
    await expect(codes(page).nth(0)).toHaveText('R4');
    await header.click();
    await expect(codes(page).nth(0)).toHaveText('R3');
    // sorting and filtering — 0 requests (the in-browser stand has no background polls); a failure names them
    expect(apiCalls.slice(before), 'requests caused by sorting').toEqual([]);

    // edit R3: 9 → empty. The row does not disappear: "no longer matches" + Refresh appear
    await cell(page, 1, 0).click();
    await page.keyboard.press('Delete');
    await expect(bar.locator('[data-tq-stale]')).toBeVisible();
    await expect(codes(page)).toHaveCount(3);
    // fx-table-filter-row-hatch: the row-level mark on the edited row's first cell, with aria text
    const marked = page.locator('revo-grid .rgCell[data-row-stale]');
    await expect(marked).toHaveCount(1);
    await expect(marked).toHaveText('R3');
    const describedBy = (await marked.getAttribute('aria-describedby')) ?? '';
    await expect(page.locator(`[id="${describedBy.split(' ').at(-1) ?? ''}"]`)).not.toBeEmpty();

    // geometry: the bar is fully inside the viewport and above the grid (no overlap with the column headers)
    const barBox = await bar.boundingBox();
    const gridBox = await page.locator('revo-grid').first().boundingBox();
    expect(barBox).not.toBeNull();
    expect(gridBox).not.toBeNull();
    expect(barBox!.x).toBeGreaterThanOrEqual(0);
    expect(barBox!.x + barBox!.width).toBeLessThanOrEqual(width);
    expect(barBox!.y + barBox!.height).toBeLessThanOrEqual(gridBox!.y + 1);
    await page.screenshot({ path: info.outputPath(`table-filter-${String(width)}.png`), fullPage: false });

    await bar.locator('[data-tq-refresh]').click();
    await expect(codes(page)).toHaveCount(2);
    await expect(bar.locator('[data-tq-stale]')).toHaveCount(0);
    await expect(page.locator('revo-grid .rgCell[data-row-stale]')).toHaveCount(0);

    await bar.locator('[data-tq-clear]').click();
    await expect(codes(page)).toHaveCount(8);
    // the page did not get a horizontal scroll
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  });
}

for (const scheme of ['light', 'dark'] as const) {
  test(`tableQuery: a filter that matches nothing keeps the bar, Clear filter brings the rows back — ${scheme}`, async ({ page }, info) => {
    await page.emulateMedia({ colorScheme: scheme });
    await page.setViewportSize({ width: 1366, height: 800 });
    await openWithValues(page);
    const bar = page.locator('[data-table-query-bar]');
    await page.locator('[data-tq-add]').click();
    await page.locator('[data-tq-column="QTY"]').click();
    await page.locator('[data-tq-operator]').selectOption('gt');
    await page.locator('[data-tq-value]').fill('1000');
    await page.locator('[data-tq-apply]').click();

    const message = page.locator('[data-tq-no-match]');
    await expect(message).toBeVisible();
    await expect(codes(page)).toHaveCount(0);
    await expect(bar.locator('[data-tq-chip]')).toHaveCount(1);
    for (const rule of ['color-contrast', 'button-name']) {
      expect(await axeViolations(page, rule, '[data-tq-no-match]'), `${scheme}: axe ${rule}`).toEqual([]);
    }
    await page.screenshot({ path: info.outputPath(`table-filter-no-match-${scheme}.png`) });
    await message.locator('[data-tq-no-match-clear]').click();
    await expect(codes(page)).toHaveCount(8);
    await expect(message).toHaveCount(0);

    // the stale text of the bar is readable in both themes
    await filterNotEmpty(page);
    await cell(page, 1, 0).click();
    await page.keyboard.press('Delete');
    await expect(bar.locator('[data-tq-stale]')).toBeVisible();
    expect(await axeViolations(page, 'color-contrast', '[data-table-query-bar]'), `${scheme}: axe color-contrast (stale)`).toEqual([]);
  });
}

test.describe.configure({ retries: 0 });
for (const time of Array.from({ length: 20 }, (_, n) => n + 1)) for (const scheme of ['light'] as const) {
  test(`REPEAT20 ${String(time)}: keyboard, aria and axe — ${scheme}`, async ({ page }, info) => {
    await page.emulateMedia({ colorScheme: scheme });
    await page.setViewportSize({ width: 1366, height: 800 });
    await openWithValues(page);

    // Ctrl+Shift+L focuses the bar's "+ Filter"; Esc returns focus to the grid.
    await cell(page, 1, 0).click();
    await page.keyboard.press('Control+Shift+L');
    await expect(page.locator('[data-tq-add]')).toBeFocused();
    await page.keyboard.press('Escape');
    await expect.poll(() => page.evaluate(() => document.activeElement?.closest('revo-grid') !== null)).toBe(true);

    await filterNotEmpty(page);
    const header = page.locator('revo-grid .rgHeaderCell', { hasText: 'QTY' }).first();
    await header.click();
    await expect(page.locator('revo-grid [aria-sort="ascending"]')).toHaveCount(1);
    await expect(page.locator('[data-tq-live]')).toHaveAttribute('aria-live', 'polite');
    await expect(page.locator('[data-tq-live]')).toContainText('3');
    await expect(page.locator('[data-tq-count]')).toContainText('3');

    for (const rule of ['color-contrast', 'button-name', 'aria-allowed-attr', 'aria-valid-attr-value', 'aria-required-attr']) {
      expect(await axeViolations(page, rule, '[data-table-query-bar]'), `${scheme}: axe ${rule} (bar)`).toEqual([]);
    }
    for (const rule of ['aria-allowed-attr', 'aria-valid-attr-value']) {
      expect(await axeViolations(page, rule, 'revo-grid'), `${scheme}: axe ${rule} (grid headers)`).toEqual([]);
    }

    // The condition editor (dialog) too.
    await page.locator('[data-tq-add]').click();
    await expect(page.locator('[data-tq-editor]')).toBeVisible();
    for (const rule of ['color-contrast', 'button-name', 'aria-allowed-attr', 'label']) {
      expect(await axeViolations(page, rule, '[data-tq-editor]'), `${scheme}: axe ${rule} (editor)`).toEqual([]);
    }
    await page.screenshot({ path: info.outputPath(`table-filter-1366-${scheme}.png`), fullPage: false });
  });
}

/**
 * Owner 11.12 «no empty bands in the document»: without a filter «+ Filter» stands in the toolbar row next to «View» and nothing is
 * added between the toolbar and the hint; the chips row comes only with a condition; the button never moves.
 */
for (const width of [1366, 1600]) {
  test(`tableQuery: «+ Filter» is in the toolbar row, a second row only with a filter — ${String(width)} px`, async ({ page }, info) => {
    await page.setViewportSize({ width, height: 800 });
    await openWithValues(page);
    const add = page.locator('[data-grid-toolbar] [data-tq-add]');
    const view = page.locator('[data-grid-view-menu]');
    const gridTop = async (): Promise<number> => (await page.locator('revo-grid').first().boundingBox())!.y;
    const box = async (): Promise<{ x: number; y: number; width: number; height: number }> => (await add.boundingBox())!;

    const idle = await box();
    const viewBox = (await view.boundingBox())!;
    expect(Math.abs(idle.y + idle.height / 2 - (viewBox.y + viewBox.height / 2)), 'one row with «View»').toBeLessThanOrEqual(1);
    expect(idle.x, 'right after «View»').toBeGreaterThanOrEqual(viewBox.x + viewBox.width);
    expect(idle.x - (viewBox.x + viewBox.width)).toBeLessThanOrEqual(16);
    await expect(page.locator('[data-table-query-bar]')).toHaveCount(0);
    const toolbar = (await page.locator('[data-grid-toolbar]').boundingBox())!;
    const hint = (await page.locator('[data-formula-bar]').first().boundingBox())!;
    expect(hint.y - (toolbar.y + toolbar.height), 'toolbar → hint').toBeLessThanOrEqual(12);
    const top = await gridTop();
    await page.screenshot({ path: info.outputPath(`filter-button-idle-${String(width)}.png`) });

    await add.click();
    await expect(page.locator('[data-tq-editor]')).toBeVisible();
    expect(await box(), 'the button stays while the editor is open').toEqual(idle);
    expect(await gridTop()).toBe(top);
    await page.keyboard.press('Escape');

    await filterNotEmpty(page);
    expect(await box(), 'the button stays when the chips row appears').toEqual(idle);
    const bar = (await page.locator('[data-table-query-bar]').boundingBox())!;
    expect(bar.y).toBeGreaterThanOrEqual(idle.y + idle.height);
    await page.screenshot({ path: info.outputPath(`filter-button-active-${String(width)}.png`) });

    await page.locator('[data-tq-clear]').click();
    await expect(page.locator('[data-table-query-bar]')).toHaveCount(0);
    expect(await gridTop(), 'the grid is back in its place').toBe(top);
    await expect(add).toBeFocused();
  });
}

test('tableQuery: navigation to a row hidden by the filter — message, "clear filter" goes to the row', async ({ page }) => {
  await page.setViewportSize({ width: 1366, height: 800 });
  await openWithValues(page);
  await filterNotEmpty(page); // R2, R3, R4 shown; R5 (empty QTY) hidden

  await page.evaluate(() => (window as unknown as { __standNavigate: (rowKey: string) => void }).__standNavigate('R5'));
  const notice = page.locator('[data-testid="tq-hidden-row"]');
  await expect(notice).toBeVisible();
  await expect(notice).toHaveAttribute('role', 'status');
  await expect(codes(page)).toHaveCount(3);

  await notice.locator('[data-tq-show-hidden]').click();
  await expect(codes(page)).toHaveCount(8);
  await expect(notice).toHaveCount(0);
  // R5 is the fifth document row; its QTY cell carries the navigation highlight.
  await expect(cell(page, 1, 4)).toHaveClass(/ecr-cell-nav-target/);
});

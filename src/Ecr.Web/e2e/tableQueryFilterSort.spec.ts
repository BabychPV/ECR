import { expect, test, type Page } from '@playwright/test';

/**
 * integ-table-filter-sort: фільтри й сортування в СПРАВЖНЬОМУ `DocumentGrid` у браузері (RevoGrid, реальні події).
 * Стенд БД не потрібен (сервер у браузері, `DocumentGridGateStandPage`):
 * `ECR_E2E_OPTIONAL=1 npx playwright test e2e/tableQueryFilterSort.spec.ts`.
 * Шлях: рядок-запит → фільтр «QTY не порожнє» → сортування заголовком → правка «рядок перестав відповідати» лишає рядок
 * (штрих-індикатор) → Refresh прибирає → Очистити все. Знімки 1366 і 1600 px; 0 запитів на дію.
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

for (const width of [1366, 1600]) {
  test(`фільтр, сортування, правка не прибирає рядок, Refresh — ${String(width)} px`, async ({ page }, info) => {
    await page.setViewportSize({ width, height: 800 });
    const apiCalls: string[] = [];
    page.on('request', (request) => { if (request.url().includes('/api/')) apiCalls.push(`${request.method()} ${request.url()}`); });
    await page.goto(DocStand);
    await expect(cell(page, 1, 0)).toBeVisible({ timeout: 30_000 });

    await type(page, 1, '5'); // R2
    await type(page, 2, '9'); // R3
    await type(page, 3, '1'); // R4
    // автозбереження (стаб у браузері): чекаємо умову, а не час
    await expect.poll(() => page.evaluate(() => (window as unknown as { __standPatches?: unknown[] }).__standPatches?.length ?? 0)).toBeGreaterThanOrEqual(3);

    const bar = page.locator('[data-table-query-bar]');
    await expect(bar).toBeVisible();
    await bar.locator('[data-tq-add]').click();
    await page.locator('[data-tq-column="QTY"]').click();
    await page.locator('[data-tq-operator]').selectOption('notEmpty');
    await page.locator('[data-tq-apply]').click();
    await expect(codes(page)).toHaveCount(3);
    await expect(bar.locator('[data-tq-count]')).toContainText('3');

    const before = apiCalls.length;
    // заголовок QTY: клік — за зростанням (R4=1, R2=5, R3=9), ще клік — за спаданням
    const header = page.locator('revo-grid .rgHeaderCell', { hasText: 'QTY' }).first();
    await header.click();
    await expect(codes(page).nth(0)).toHaveText('R4');
    await header.click();
    await expect(codes(page).nth(0)).toHaveText('R3');
    expect(apiCalls.length).toBe(before); // сортування й фільтр — 0 запитів

    // правка R3: 9 → порожньо. Рядок не зникає: з'являється «більше не відповідає» + Refresh
    await cell(page, 1, 0).click();
    await page.keyboard.press('Delete');
    await expect(bar.locator('[data-tq-stale]')).toBeVisible();
    await expect(codes(page)).toHaveCount(3);
    await page.screenshot({ path: info.outputPath(`table-filter-${String(width)}.png`), fullPage: false });

    await bar.locator('[data-tq-refresh]').click();
    await expect(codes(page)).toHaveCount(2);
    await expect(bar.locator('[data-tq-stale]')).toHaveCount(0);

    await bar.locator('[data-tq-clear]').click();
    await expect(codes(page)).toHaveCount(8);
    // сторінка не отримала горизонтального скролу
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  });
}

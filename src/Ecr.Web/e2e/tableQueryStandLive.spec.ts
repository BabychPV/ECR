import { expect, test, type Page } from '@playwright/test';
import { SlicePath, sliceBody } from './sliceWire';

/**
 * integ-table-filter-sort: РЕАЛЬНИЙ стенд (`tools/e2e-stand.ps1` / `e2e-stand.yml`, `-Grep tableQueryStandLive`).
 * Знімки 1366 і 1600 px з справжньою темою й текстами; видимий час застосування фільтра («Apply» -> сітка перемальована,
 * два кадри) — медіана й найгірше за 10 повторів на найбільшій таблиці документа стенда; розмір таблиці пишеться в
 * анотацію й у stdout. Запитів до `/api/` на дію немає. Без стенда падає (honesty-guard).
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const DocumentId = process.env['ECR_E2E_DOCUMENT'] ?? '';

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first()).toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

const frames = (page: Page): Promise<void> => page.evaluate(() => new Promise<void>((done) => requestAnimationFrame(() => requestAnimationFrame(() => done()))));

for (const width of [1366, 1600]) {
  test(`tableQueryStandLive: фільтр на справжньому стенді, ${String(width)} px`, async ({ page }, info) => {
    test.setTimeout(240_000);
    if (PeriodKey === '' || DocumentId === '') throw new Error('стенда немає: ECR_E2E_PERIOD/ECR_E2E_DOCUMENT (tools/e2e-stand.ps1)');
    await page.setViewportSize({ width, height: 900 });
    const sizes: { rows: number; columns: number }[] = [];
    page.on('response', async (response) => {
      if (!SlicePath.test(new URL(response.url()).pathname) || !response.ok()) return;
      try {
        const slice = sliceBody<{ rows: unknown[]; columns: unknown[] }>(await response.json());
        sizes.push({ rows: slice.rows.length, columns: slice.columns.length });
      } catch { /* не зріз */ }
    });
    await signIn(page);
    await page.goto(`/documents/${DocumentId}?periodKey=${PeriodKey}`);
    const grid = page.locator('revo-grid').first();
    await expect(grid.locator('revogr-data .rgCell').first()).toBeVisible({ timeout: 60_000 });
    const bar = page.locator('[data-table-query-bar]').first(); // appears with the first condition
    const add = page.locator('[data-grid-toolbar] [data-tq-add]').first();
    await expect(add).toBeVisible();
    const size = sizes.sort((a, b) => b.rows * b.columns - a.rows * a.columns)[0] ?? { rows: 0, columns: 0 };

    const apiBefore: string[] = [];
    page.on('request', (request) => { if (request.url().includes('/api/')) apiBefore.push(request.url()); });
    const times: number[] = [];
    for (let i = 0; i < 10; i++) {
      await add.click();
      await page.locator('[data-tq-column]').first().click();
      await page.locator('[data-tq-operator]').selectOption('notEmpty');
      const t0 = Date.now();
      const before = apiBefore.length;
      await page.locator('[data-tq-apply]').click();
      await expect(bar.locator('[data-tq-chip]')).toHaveCount(1);
      await frames(page);
      times.push(Date.now() - t0);
      expect(apiBefore.length, 'фільтр не має робити запитів до сервера').toBe(before);
      if (i === 0) await page.screenshot({ path: info.outputPath(`stand-filter-${String(width)}.png`) });
      await bar.locator('[data-tq-clear]').click();
    }
    const sorted = [...times].sort((a, b) => a - b);
    const report = `[stand-perf] ${String(width)}px table ${String(size.rows)}x${String(size.columns)}: apply->repaint median ${String(sorted[5])} ms, worst ${String(sorted[9])} ms (n=10)`;
    process.stdout.write(report + '\n');
    info.annotations.push({ type: 'stand-perf', description: report });
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  });
}

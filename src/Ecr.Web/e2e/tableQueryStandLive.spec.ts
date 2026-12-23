import { expect, test, type Page } from '@playwright/test';
import { causedByActions, learnOwnRequests, recordRequests, waitForFirstLoad } from './backgroundRequests';
import { SlicePath, sliceBody } from './sliceWire';
import { firstDataCell } from './gridCells';

/**
 * integ-table-filter-sort: РЕАЛЬНИЙ стенд (`tools/e2e-stand.ps1` / `e2e-stand.yml`, `-Grep tableQueryStandLive`).
 * Знімки 1366 і 1600 px з справжньою темою й текстами; видимий час застосування фільтра («Apply» -> сітка перемальована,
 * два кадри) — медіана й найгірше за 10 повторів на найбільшій таблиці документа стенда; розмір таблиці пишеться в
 * анотацію й у stdout. Дія фільтра не дає жодного запиту до `/api/` (власні опитування сторінки вивчено окремо,
 * `backgroundRequests.ts`), і тест сам доводить, що такий запит помітив би. Без стенда падає (honesty-guard).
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
    const url = `/documents/${DocumentId}?periodKey=${PeriodKey}`;
    const addIn = (tab: Page) => tab.locator('[data-grid-toolbar] [data-tq-add]').first();
    const ready = async (tab: Page): Promise<void> => {
      await expect(firstDataCell(tab.locator('revo-grid').first())).toBeVisible({ timeout: 60_000 });
      await expect(addIn(tab)).toBeVisible();
    };
    const own = await learnOwnRequests(page, url, ready, (tab) => tab.locator('[data-grid-view-menu]').first().click());
    const { background, firstLoad } = own;
    process.stdout.write(`[background] ${String(width)}px: ${[...background].join(' | ')}\n[first load] ${String(width)}px: ${[...firstLoad].join(' | ')}\n`);
    // Дані таблиці й перелік обов'язкових комірок - завантаження, а не опитування: повторне через фільтр має бути помічене.
    const requiredInputs = `/api/v1/documents/${DocumentId}/required-inputs`;
    const pathOf = (key: string): string => key.split(' ')[1] ?? '';
    expect([...background].filter((key) => SlicePath.test(pathOf(key)) || pathOf(key) === requiredInputs), 'завантаження прийнято за фонове опитування').toEqual([]);
    expect([...firstLoad].map(pathOf), 'перше відкриття читає обовʼязкові комірки').toContain(requiredInputs);

    const requests = recordRequests(page);
    await page.goto(url);
    await ready(page);
    const bar = page.locator('[data-table-query-bar]').first(); // appears with the first condition
    const add = addIn(page);
    await waitForFirstLoad(requests, own);
    requests.seen.length = 0; // відкриття сторінки закінчено: далі рахуємо дії
    const size = sizes.sort((a, b) => b.rows * b.columns - a.rows * a.columns)[0] ?? { rows: 0, columns: 0 };

    const Actions = 10;
    const times: number[] = [];
    for (let i = 0; i < Actions; i++) {
      await add.click();
      await page.locator('[data-tq-column]').first().click();
      await page.locator('[data-tq-operator]').selectOption('notEmpty');
      const t0 = Date.now();
      requests.action = i;
      await page.locator('[data-tq-apply]').click();
      await expect(bar.locator('[data-tq-chip]')).toHaveCount(1);
      await frames(page);
      times.push(Date.now() - t0);
      requests.action = null;
      if (i === 0) await page.screenshot({ path: info.outputPath(`stand-filter-${String(width)}.png`) });
      await bar.locator('[data-tq-clear]').click();
    }
    expect(causedByActions(requests.seen, background, Actions), 'фільтр не має робити запитів до сервера').toEqual([]);

    // Доказ, що перевірка щось ловить: зріз і повторне читання обов'язкових комірок, додані на Apply, та опитування з кожним Apply.
    const slice = `/api/v1/documents/${DocumentId}/tables/0/compact`;
    const added = [slice, `${requiredInputs}?periodKey=${PeriodKey}`];
    await page.evaluate((paths) => {
      document.addEventListener('click', (event) => {
        if ((event.target as Element | null)?.closest('[data-tq-apply]') != null) for (const path of paths) void fetch(path);
      }, { capture: true });
    }, added);
    const from = requests.seen.length;
    await add.click();
    await page.locator('[data-tq-column]').first().click();
    await page.locator('[data-tq-operator]').selectOption('notEmpty');
    const probe = Promise.all(added.map((path) => page.waitForRequest((request) => request.url().endsWith(path))));
    await page.locator('[data-tq-apply]').click();
    await probe;
    expect(causedByActions(requests.seen.slice(from), background, 1).map((line) => new URL(line.split(' ')[1] ?? '').pathname), 'додані запити мали бути помічені').toEqual([slice, requiredInputs]);
    const [poll] = background;
    if (poll !== undefined) {
      const everyTime = Array.from({ length: Actions }, (_, action) => ({ key: poll, url: poll, action }));
      expect(causedByActions(everyTime, background, Actions), 'запит із кожним Apply — не опитування').toHaveLength(Actions);
      expect(causedByActions(everyTime.slice(0, 3), background, Actions), 'опитування, що випадково збіглося').toEqual([]);
    }
    const sorted = [...times].sort((a, b) => a - b);
    const report = `[stand-perf] ${String(width)}px table ${String(size.rows)}x${String(size.columns)}: apply->repaint median ${String(sorted[5])} ms, worst ${String(sorted[9])} ms (n=10)`;
    process.stdout.write(report + '\n');
    info.annotations.push({ type: 'stand-perf', description: report });
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  });
}

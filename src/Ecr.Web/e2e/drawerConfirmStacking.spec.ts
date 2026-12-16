import { expect, test, type Page } from '@playwright/test';
import { signIn } from './multiSheet';

/**
 * Живий дефект 16.12: `/admin/jobs` → шторка запущеної задачі → «Cancel job» — підтвердження малювалось ПІД шторкою
 * (шторка і `Modal` мали однаковий `z-index` 200; на 1024 px кнопки діалогу були повністю перекриті).
 *
 * ⚠ На стенді немає надійної запущеної задачі, тож перелік задач і статус однієї з них підміняються `page.route`
 * (стан `Running`); решта — справжня сторінка, шторка і діалог. Перевірка — `document.elementFromPoint` у центрі кнопок
 * діалогу: зверху має бути саме кнопка, а не шторка.
 */

const JobId = 'e2e-stacking-job-1';

async function mockRunningJob(page: Page): Promise<void> {
  const now = new Date().toISOString();
  await page.route(
    (url) => url.pathname === '/api/v1/jobs' || url.pathname === `/api/v1/jobs/${JobId}`,
    async (route) => {
      const path = new URL(route.request().url()).pathname;
      const summary = {
        jobCode: 'IRecalculationJob',
        jobId: JobId,
        percent: 40,
        startedAt: now,
        updatedAt: now,
        state: 'Running',
        effectiveState: 'Running',
        message: null,
      };
      const body = path === '/api/v1/jobs' ? [summary] : { ...summary, error: null, message: null };
      await route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
    },
  );
}

/** Чи лежить кнопка зверху в центрі власного прямокутника. */
async function isTopmost(page: Page, selector: string): Promise<boolean> {
  return page.evaluate((sel) => {
    const el = document.querySelector(sel);
    if (el === null) return false;
    const r = el.getBoundingClientRect();
    const top = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);

    return top !== null && (top === el || el.contains(top));
  }, selector);
}

test.describe('drawerConfirmStacking: a confirm opened from a side panel stacks above it', () => {
  test.describe.configure({ timeout: 120_000 });

  for (const width of [1366, 1024]) {
    test(`jobs panel: the Cancel job confirm buttons are the top elements at ${String(width)} px`, async ({ page }) => {
      await signIn(page);
      await mockRunningJob(page);
      await page.setViewportSize({ width, height: 800 });
      await page.goto(`/admin/jobs?panel=${JobId}`);

      // Корінь `[data-panel]` шторки Mantine без розміру (Playwright вважає його hidden) — дивимось на сам діалог шторки,
      // як editAssignments.spec.ts.
      const panel = page.locator(`[data-panel="${JobId}"] [role="dialog"]`);
      await expect(panel).toBeVisible();
      await panel.getByRole('button', { name: /^Cancel job$/ }).click();

      const confirm = page.locator('.mantine-Modal-content');
      await expect(confirm).toBeVisible();
      await confirm.getByRole('button', { name: /^Cancel job$/ }).evaluate((el) => {
        el.setAttribute('data-e2e-confirm', 'yes');
      });
      await confirm.getByRole('button', { name: /^Cancel$/ }).evaluate((el) => {
        el.setAttribute('data-e2e-confirm', 'no');
      });

      expect(await isTopmost(page, '[data-e2e-confirm="yes"]'), 'кнопка підтвердження накрита шторкою').toBe(true);
      expect(await isTopmost(page, '[data-e2e-confirm="no"]'), 'кнопка скасування накрита шторкою').toBe(true);
    });
  }
});

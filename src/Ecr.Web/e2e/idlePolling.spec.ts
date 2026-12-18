import { expect, test, type Page } from '@playwright/test';
import { signIn } from './multiSheet';

/**
 * ✎ fx-live-b88-meds AC-2 / AC-P / AC-U (тестер b88: `GET /api/v1/jobs` кожні 5-12 с у простої): у простої вкладка не опитує
 * перелік задач частіше за 30 с — не більше 2 запитів на хвилину; з урахуванням вікна обслуговування (60 с) усіх фонових
 * запитів — не більше 3 на хвилину. Тисяча вкладок не мають давати постійного навантаження.
 *
 * Доказ — мережа браузера: після входу і дотягування (3 с) вікно спостереження 60 с.
 * Дві різні сторінки (AC-U): перелік документів і перелік проєктів.
 *
 * Запуск: workflow `e2e-stand` з `grep: idlePolling` або `tools/e2e-stand.ps1 -Grep idlePolling`.
 */
const WatchMs = 60_000;
const SettleMs = 3_000;
const JobsList = /\/api\/v1\/jobs\?/;

async function watchIdle(page: Page): Promise<{ all: string[]; jobs: string[] }> {
  await page.waitForTimeout(SettleMs);
  const all: string[] = [];
  const onRequest = (request: { method: () => string; url: () => string }): void => {
    const url = new URL(request.url());
    if (!url.pathname.startsWith('/api/')) return;
    all.push(`${request.method()} ${url.pathname}${url.search}`);
  };
  page.on('request', onRequest);
  await page.waitForTimeout(WatchMs);
  page.off('request', onRequest);

  return { all, jobs: all.filter((label) => JobsList.test(label)) };
}

test.describe('Опитування задач у простої', () => {
  test.describe.configure({ timeout: 180_000 });

  for (const route of ['/documents', '/projects']) {
    test(`${route}: GET /jobs не частіше за 30 с, фонових запитів ≤ 3 на хвилину`, async ({ page }) => {
      await page.setViewportSize({ width: 1366, height: 900 });
      await signIn(page);
      await page.goto(route);
      await expect(page.getByRole('heading').first()).toBeVisible({ timeout: 30_000 });

      const seen = await watchIdle(page);
      expect(seen.jobs.length, `GET /jobs у простої за ${String(WatchMs / 1000)} с: ${seen.jobs.join(' | ')}`).toBeLessThanOrEqual(2);
      expect(seen.all.length, `фонові запити в простої: ${seen.all.join(' | ')}`).toBeLessThanOrEqual(3);
    });
  }
});

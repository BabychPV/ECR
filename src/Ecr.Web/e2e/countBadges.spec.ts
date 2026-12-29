import { expect, test } from '@playwright/test';
import { Empty, user, whole } from './badges';
import { serveWorld } from './gridWorld';

/**
 * F358: the counters of "My tasks" are read whole with one, two and three digits and with "50+". Made-up answers of the server in the
 * browser (`gridWorld.ts`), no stand is needed.
 */
test('countBadges: the counters of "My tasks" with one, two and three digits', async ({ page }, info) => {
  test.setTimeout(240_000);
  await page.setViewportSize({ width: 1600, height: 900 });
  let jobs = 0;
  let waiting: { count: number; more: boolean } = { count: 0, more: false };
  await serveWorld(page, Empty, 'en', (at) => {
    if (at === '/me') return user('en');
    if (at === '/jobs') return Array.from({ length: jobs }, (_, index) => ({ jobCode: 'demo', jobId: `demo-${String(index)}`, percent: 0, state: 'Running' }));
    if (at === '/me/approval-queue') {
      return {
        items: Array.from({ length: waiting.count }, (_, index) => ({ documentId: index + 1, periodKey: 202_612, sheetCode: 'S', sheetDefId: 1 })),
        nextCursor: waiting.more ? 'next' : null, totalCount: null,
      };
    }

    return undefined;
  });
  for (const [active, queue] of [
    [1, { count: 1, more: false }],
    [15, { count: 15, more: false }],
    [150, { count: 150, more: false }],
    [15, { count: 50, more: true }],
  ] as const) {
    jobs = active;
    waiting = queue;
    await page.goto('/_key-commit-gate');
    await page.goto('/admin/jobs');
    const text = `${String(queue.count)}${queue.more ? '+' : ''}`;
    const where = `${String(active)} running, ${text} waiting`;
    await expect(page.locator('[data-my-tasks-active]'), where).toHaveText(String(active), { timeout: 100_000 });
    await expect(page.locator('[data-my-tasks-waiting]'), where).toHaveText(text);
    const badges = page.locator('[data-my-tasks-active], [data-my-tasks-waiting]');
    await page.locator('header').first().screenshot({ path: info.outputPath(`my-tasks-${String(active)}-${text}.png`) });
    await whole(badges, where);
    for (const box of await badges.evaluateAll((elements) => elements.map((element) => ({ text: element.textContent ?? '', width: element.getBoundingClientRect().width, height: element.getBoundingClientRect().height })))) {
      // One digit stays a circle, more digits widen it.
      if (box.text.length === 1) expect.soft(Math.abs(box.width - box.height), `${where}: ${JSON.stringify(box)}`).toBeLessThanOrEqual(1);
      else expect.soft(box.width, `${where}: ${JSON.stringify(box)}`).toBeGreaterThan(box.height);
    }
  }
});

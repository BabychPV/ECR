import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type Page } from '@playwright/test';

/**
 * fx-table-filter-freeze-counts (owner 22.12: «the interface freezes while the filter is applied; we must just see that something is
 * going on»): a long made-up table in the REAL grid in a browser (`DocumentGridGateStandPage`, no server).
 * Longest main-thread tasks go to the output; the limits here are for a development build on a shared runner, so they are wide - the
 * freeze was 0.8-1.1 s. The exact guard is `rowAttention.linear.test.ts` (row visits, not time).
 */
test.describe.configure({ timeout: 240_000 });
const Shots = 'test-results/filter-freeze-1222';
const rows = (page: Page) => page.locator('revo-grid revogr-data[type="rgRow"] .rgCell');

async function open(page: Page, query: string): Promise<void> {
  await page.setViewportSize({ width: 1600, height: 900 });
  await page.addInitScript(() => {
    // The stand page is a DEVELOPMENT build: React compares the props of every component there to draw its tracks in the browser's
    // performance panel - 1.6 s for 6,430 rows, not a single line of which is in a production build. Without `console.timeStamp`, looked
    // up when React loads, it does not start.
    Object.defineProperty(console, 'timeStamp', { value: undefined });
    const store = window as unknown as { __tasks: number[]; __last: number };
    store.__tasks = [];
    store.__last = 0;
    new PerformanceObserver((list) => {
      for (const entry of list.getEntries()) store.__tasks.push(Math.round(entry.duration));
      store.__last = performance.now();
    }).observe({ type: 'longtask' });
  });
  await page.goto(`/_key-commit-gate/document?${query}`);
  await expect(rows(page).first()).toBeVisible({ timeout: 120_000 });
  await quiet(page);
}
/** The main thread has been free of long tasks for 2 s: work left over from the step before is not counted in the next one. */
async function quiet(page: Page): Promise<void> {
  await page.waitForFunction(() => performance.now() - (window as unknown as { __last: number }).__last > 2_000, null, { polling: 200, timeout: 120_000 });
}
const longest = (page: Page): Promise<number> =>
  page.evaluate(() => {
    const store = window as unknown as { __tasks: number[] };
    const found = Math.max(0, ...store.__tasks);
    store.__tasks = [];

    return found;
  });

async function choose(page: Page, column: string, value: string): Promise<void> {
  await page.locator('[data-tq-add]').click();
  await page.locator(`[data-tq-column="${column}"]`).click();
  await page.locator('[data-tq-editor]').getByRole('checkbox', { name: new RegExp(`^${value} \\(`) }).check();
}
const apply = (page: Page): Promise<void> => page.locator('[data-tq-apply]').click();
const count = (page: Page) => page.locator('[data-tq-count]');
/** The text of the catalog, or the bare key with its numbers when the page has no server to take the catalog from. */
const shownOf = (shown: number, total: number): RegExp => new RegExp(`${String(shown)} of ${String(total)}|shown=${String(shown)}, total=${String(total)}`);

test('tableQueryResponsive: 6,430 × 60 — two filters, clearing and an edit without a freeze', async ({ page }) => {
  await open(page, 'big=6430x60');
  await longest(page);
  const report: string[] = [];
  const step = async (name: string, run: () => Promise<void>, limit = 400): Promise<void> => {
    await run();
    await quiet(page);
    const ms = await longest(page);
    report.push(`${name}: ${String(ms)} ms`);
    expect.soft(ms, name).toBeLessThan(limit);
  };
  await step('value list of the first filter', () => choose(page, 'K1', '1'));
  await step('first filter', () => apply(page));
  await expect(count(page)).toContainText(shownOf(6269, 6430));
  await step('value list of the second filter', () => choose(page, 'K2', '5'));
  await step('second filter', () => apply(page));
  await expect(count(page)).toContainText(shownOf(482, 6430));
  await step('clear', () => page.locator('[data-tq-clear]').click());
  await step('edit', async () => {
    await page.locator('revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="1"][data-rgrow="2"]').click();
    await page.keyboard.type('5');
    await page.keyboard.press('Enter');
  });
  console.log(`[filter 6430x60] longest task — ${report.join('; ')}`);
});

test('tableQueryResponsive: 30,000 × 60 on a slow processor — a progress line appears, the page answers, Cancel and Esc work, the result comes', async ({ page }) => {
  await open(page, 'big=30000x60');
  const cdp = await page.context().newCDPSession(page);
  mkdirSync(Shots, { recursive: true });
  // Pressed the moment the line appears, in the page itself: on a fast machine the work would be over before the test gets there.
  const cancelWhenShown = (how: 'button' | 'Escape'): Promise<void> =>
    page.evaluate(
      (way) =>
        new Promise<void>((resolve, reject) => {
          const started = performance.now();
          const look = (): void => {
            const button = document.querySelector<HTMLElement>('[data-tq-cancel]');
            if (button !== null) {
              if (way === 'button') button.click();
              else document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
              resolve();
            } else if (performance.now() - started > 60_000) reject(new Error('the progress line did not appear'));
            else setTimeout(look, 10);
          };
          look();
        }),
      how,
    );
  for (const way of ['button', 'Escape'] as const) {
    await cdp.send('Emulation.setCPUThrottlingRate', { rate: 1 });
    await choose(page, 'K1', '1');
    await cdp.send('Emulation.setCPUThrottlingRate', { rate: 20 });
    const cancelled = cancelWhenShown(way);
    await page.locator('[data-tq-apply]').evaluate((element) => (element as HTMLElement).click());
    await cancelled;
    await expect(page.locator('[data-tq-chip]'), way).toHaveCount(0, { timeout: 60_000 });
    await expect(page.locator('[data-tq-busy]')).toHaveCount(0);
  }

  await cdp.send('Emulation.setCPUThrottlingRate', { rate: 1 });
  await choose(page, 'K1', '1');
  await apply(page);
  await expect(count(page)).toContainText(shownOf(29250, 30000), { timeout: 60_000 });
  await expect(page.locator('[data-tq-busy]')).toHaveCount(0);
});

test('tableQueryResponsive: numbers in the second filter follow the first; groups are named apart; pictures', async ({ page }) => {
  await open(page, 'big=6430x60&groups=1');
  mkdirSync(Shots, { recursive: true });
  await choose(page, 'K3', '14');
  await apply(page);
  await expect(count(page)).toContainText(/rows of data|countData/);
  const shown = /(?:shown=)?(\d+)/.exec((await count(page).innerText()).trim())?.[1] ?? '';
  await expect(page.getByTestId('grid-status-size')).toContainText(new RegExp(`(Rows: |rows=)${shown}\\D`));
  await expect(page.getByTestId('grid-status-size')).toContainText(/group and total rows|structureRows/);

  // K3 = 14 leaves a part of K2; the numbers of K2 add up to the rows that are shown.
  await page.locator('[data-tq-add]').click();
  await page.locator('[data-tq-column="K2"]').click();
  const labels = page.locator('[data-tq-editor] .mantine-Checkbox-label');
  await expect(labels.first()).toContainText('(');
  const numbers = (await labels.allInnerTexts()).map((text) => Number(/\((\d+)\)$/.exec(text)?.[1]));
  expect(numbers.reduce((sum, n) => sum + n, 0)).toBe(Number(shown));
  expect([...numbers].sort((a, b) => b - a)).toEqual(numbers);
  for (const scheme of ['light', 'dark'] as const) {
    await page.evaluate((value) => document.documentElement.setAttribute('data-mantine-color-scheme', value), scheme);
    await page.waitForTimeout(300);
    await page.screenshot({ path: path.join(Shots, `facets-1600-${scheme}.png`) });
  }
});

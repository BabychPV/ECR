import { expect, test, type Page } from '@playwright/test';

/**
 * E13: the speed of the grid library on a large table, to compare two versions of it: the first drawing, opening a cell by a digit, a step by
 * an arrow key and drawing the rows after a jump of the scroll. Only prints the numbers (median, 90th percentile): the machine decides them.
 */
const Page500x60 = '/_key-commit-gate/document?big=500x60';
const Cell = 'revo-grid revogr-data[type="rgRow"] .rgCell[data-rgrow]';

const told = (name: string, values: readonly number[]): void => {
  const sorted = [...values].sort((a, b) => a - b);
  const at = (part: number): string => (sorted[Math.min(sorted.length - 1, Math.floor(sorted.length * part))] ?? Number.NaN).toFixed(1);
  console.log(`[gridSpeed] ${name}: median ${at(0.5)} ms, p90 ${at(0.9)} ms, n ${String(sorted.length)}`);
};

async function open(page: Page): Promise<void> {
  await page.goto(Page500x60);
  await expect(page.locator(Cell).first()).toBeVisible({ timeout: 60_000 });
}

test('gridSpeed: a table of 500 x 60', async ({ page }) => {
  test.setTimeout(600_000);
  await page.addInitScript((selector) => {
    const seen = { grid: 0, cell: 0 };
    (window as unknown as { __drawn: typeof seen }).__drawn = seen;
    new MutationObserver((_, observer) => {
      if (seen.grid === 0 && document.querySelector('revo-grid') !== null) seen.grid = performance.now();
      if (document.querySelector(selector) === null) return;
      observer.disconnect();
      requestAnimationFrame(() => requestAnimationFrame(() => (seen.cell = performance.now())));
    }).observe(document, { childList: true, subtree: true });
  }, Cell);

  await open(page); // the modules are warm after this one
  const drawing: number[] = [];
  for (let i = 0; i < 15; i += 1) {
    await open(page);
    await page.waitForFunction(() => (window as unknown as { __drawn: { cell: number } }).__drawn.cell > 0);
    drawing.push(await page.evaluate(() => { const { grid, cell } = (window as unknown as { __drawn: { grid: number; cell: number } }).__drawn; return cell - grid; }));
  }
  told('first drawing', drawing);
  await page.waitForTimeout(3_000);

  // From the key to what it changed, both taken in the page.
  const timed = async (key: string, done: string): Promise<number> => {
    await page.evaluate((condition) => {
      const target = window as unknown as { __took: Promise<number> };
      const ready = new Function(`return ${condition}`) as () => unknown;
      target.__took = new Promise((resolve) => {
        window.addEventListener('keydown', () => {
          const from = performance.now();
          const look = (): void => {
            if (ready() === true) resolve(performance.now() - from);
            else if (performance.now() - from > 5_000) resolve(Number.NaN);
            else requestAnimationFrame(look);
          };
          requestAnimationFrame(look);
        }, { capture: true, once: true });
      });
    }, done);
    await page.keyboard.press(key);
    return page.evaluate(() => (window as unknown as { __took: Promise<number> }).__took);
  };

  const first = page.locator('revo-grid revogr-data[type="rgRow"] .rgCell[aria-colindex="2"][data-rgrow="1"]').first();
  await first.click();
  const opening: number[] = [];
  const arrow: number[] = [];
  for (let i = 0; i < 40; i += 1) {
    opening.push(await timed('7', `document.querySelector('.edit-input-wrapper input')?.value === '7'`));
    await page.keyboard.press('Escape');
    await page.waitForTimeout(250);
    await page.evaluate(() => {
      const target = window as unknown as { __moved: boolean };
      target.__moved = false;
      document.querySelector('revo-grid')?.addEventListener('afterfocus', () => (target.__moved = true), { once: true });
    });
    arrow.push(await timed(i % 2 === 0 ? 'ArrowDown' : 'ArrowUp', 'window.__moved === true'));
    await page.waitForTimeout(250);
  }
  told('a digit opens the cell', opening);
  told('an arrow key moves the frame', arrow);

  const jumps = await page.evaluate(async (selector) => {
    const body = document.querySelector<HTMLElement>('revogr-viewport-scroll.rgCol .vertical-inner');
    if (body === null) return [];
    const top = (): string => document.querySelector(`revo-grid revogr-viewport-scroll.rgCol ${selector.replace('revo-grid ', '')}`)?.getAttribute('data-rgrow') ?? '';
    const taken: number[] = [];
    for (let i = 1; i <= 30; i += 1) {
      const before = top();
      const from = performance.now();
      body.scrollTop = i % 2 === 1 ? 6_000 : 500;
      while (top() === before && performance.now() - from < 3_000) await new Promise((resolve) => requestAnimationFrame(resolve));
      taken.push(performance.now() - from);
      await new Promise((resolve) => setTimeout(resolve, 300));
    }
    return taken;
  }, Cell);
  told('rows after a jump of the scroll', jumps);
  expect([...drawing, ...opening, ...arrow, ...jumps].filter((value) => !Number.isFinite(value) || value >= 3_000)).toEqual([]);
});

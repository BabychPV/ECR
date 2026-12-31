import { expect, test } from '@playwright/test';
import { openWorld, type World } from './gridWorld';

/**
 * F412: with a larger text of the page («A++») the columns kept the width that was drawn for the usual letters, and a heading that had fitted was cut
 * («Runnin…»). Made-up table in the real grid (`gridWorld.ts`), no stand is needed.
 */
const Headers = ['Running total', 'Temperature', 'Concentration', 'Pressure', 'Hours', 'February', 'September', 'Fuel used', 'Density', 'Permit limit', 'Volume', 'Remainder'];
const Table: World = {
  columns: Headers.map((header, i) => ({ code: `C${String(i)}`, header, dataType: 'Decimal', scale: 2, widthPx: i % 3 === 0 ? 80 : i % 3 === 1 ? 110 : null })),
  rows: Array.from({ length: 6 }, (_, row) => ({ label: `Unit ${String(row + 1)}`, cells: Object.fromEntries(Headers.map((_header, i) => [`C${String(i)}`, 1234.5 + row + i])) })),
};

for (const size of ['normal', 'xlarge'] as const) {
  test(`text ${size} at 1366 px: every heading and number is whole, and only the table scrolls sideways`, async ({ page }) => {
    test.setTimeout(150_000);
    await page.setViewportSize({ width: 1366, height: 768 });
    await page.addInitScript((value) => {
      localStorage.setItem('ecr.textSize', value);
      document.addEventListener('DOMContentLoaded', () => document.documentElement.setAttribute('data-ecr-text-size', value));
    }, size);
    const { grid } = await openWorld(page, Table);
    await expect(page.locator('html')).toHaveAttribute('data-ecr-text-size', size);
    await page.evaluate(() => document.fonts.ready);

    const seen = new Map<string, string[]>();
    const scroller = grid.locator('revogr-viewport-scroll.rgCol');
    // The grid draws only the columns in view: go through the table to its end.
    for (let at = 0, end = false; !end; at += 500) {
      end = await scroller.evaluate((node, left) => {
        node.scrollLeft = left;
        return left + node.clientWidth >= node.scrollWidth - 1;
      }, at);
      await page.waitForTimeout(300);
      const found = await grid.evaluate((root) => {
        const cut = (node: HTMLElement): boolean => node.scrollWidth > node.clientWidth + 1 || node.scrollHeight > node.clientHeight + 4;
        return Array.from(root.querySelectorAll<HTMLElement>('revogr-viewport-scroll.rgCol .rgHeaderCell')).map((cell) => {
          const parts = [cell, ...Array.from(cell.querySelectorAll<HTMLElement>('*'))].filter((node) => {
            const style = getComputedStyle(node);
            return style.overflowX !== 'visible' && style.position !== 'absolute' && !node.hidden && !node.classList.contains('ecr-header-sr');
          });
          return { name: (cell.textContent ?? '').trim(), cut: parts.filter(cut).map((node) => `${node.className} ${String(node.clientWidth)}x${String(node.clientHeight)} of ${String(node.scrollWidth)}x${String(node.scrollHeight)}`) };
        });
      });
      for (const { name, cut } of found) seen.set(name, cut);
      const numbers = await grid.evaluate((root) =>
        Array.from(root.querySelectorAll<HTMLElement>('revogr-viewport-scroll.rgCol revogr-data[type="rgRow"] .rgCell')).filter((cell) => cell.scrollWidth > cell.clientWidth + 1).map((cell) => cell.textContent));
      expect(numbers, 'numbers that are cut').toEqual([]);
    }

    expect(seen.size, [...seen.keys()].join(' | ')).toBeGreaterThanOrEqual(Headers.length);
    expect([...seen].filter(([, cut]) => cut.length > 0)).toEqual([]);
    const page_ = await page.evaluate(() => ({ wide: document.documentElement.scrollWidth, window: window.innerWidth }));
    expect(page_.wide, 'the page itself does not scroll sideways').toBeLessThanOrEqual(page_.window);
    const inner = await scroller.evaluate((node) => ({ wide: node.scrollWidth, seen: node.clientWidth }));
    expect(inner.wide, 'the table is wider than its frame').toBeGreaterThan(inner.seen);
  });
}

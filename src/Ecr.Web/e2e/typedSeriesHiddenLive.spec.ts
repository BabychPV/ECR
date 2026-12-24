import { expect, test, type Page } from '@playwright/test';

/**
 * A series «click a cell, a value, an arrow» in a page that is not on the screen. Seen by a tester: the first and the last value were saved, those
 * between them were neither in the table nor on the server. The timers of such a page come once a second: every value was typed while the table was
 * still leaving the cell before it, and the next click dropped it.
 * Real keys and clicks on the stand page, whose server is in the browser; checked by what went to that server.
 */
const Values = [['QTY', 2, '5', 'ArrowDown'], ['QTY', 5, '8', 'ArrowUp'], ['LAST', 1, '1', 'ArrowDown'], ['LAST', 3, '3', 'ArrowUp'], ['LAST', 5, '4', 'ArrowUp'], ['LAST', 2, '2', 'Enter']] as const;

/** Timers of a hidden page in Chromium: they wait for the next whole second and then run in the order they are due. */
function hiddenPage(): void {
  let hidden = false;
  const realSet = window.setTimeout.bind(window);
  const realClear = window.clearTimeout.bind(window);
  interface Held { readonly id: number; readonly due: number; readonly run: () => void }
  const held: Held[] = [];
  let ids = 5_000_000;
  let wake: number | null = null;
  const plan = (): void => {
    if (wake !== null || held.length === 0) return;
    const first = Math.min(...held.map((one) => one.due));
    const now = performance.now();
    wake = realSet(work, Math.max(0, (hidden ? Math.ceil(Math.max(first, now + 1) / 1_000) * 1_000 : first) - now));
  };
  const work = (): void => {
    wake = null;
    const now = performance.now();
    for (;;) {
      held.sort((a, b) => a.due - b.due || a.id - b.id);
      if (held[0] === undefined || held[0].due > now) break;
      held.shift()?.run();
    }
    plan();
  };
  Object.defineProperty(document, 'visibilityState', { get: () => (hidden ? 'hidden' : 'visible') });
  Object.defineProperty(document, 'hidden', { get: () => hidden });
  Object.assign(window, {
    setTimeout: (run: (...args: unknown[]) => void, ms?: number, ...args: unknown[]): number => {
      if (!hidden) return realSet(run, ms, ...args);
      ids += 1;
      held.push({ id: ids, due: performance.now() + (ms ?? 0), run: () => run(...args) });
      plan();
      return ids;
    },
    clearTimeout: (id?: number): void => {
      const at = held.findIndex((one) => one.id === id);
      if (at >= 0) held.splice(at, 1);
      else realClear(id);
    },
    __hide: (next: boolean): void => {
      hidden = next;
      document.dispatchEvent(new Event('visibilitychange'));
      if (wake !== null) realClear(wake);
      wake = null;
      plan();
    },
  });
}

const sent = (page: Page): Promise<string[]> =>
  page.evaluate(() =>
    ((window as unknown as { __standPatches?: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[] }).__standPatches ?? [])
      .flatMap((row) => row.cells.map((one) => `${row.rowKey}.${one.columnCode}=${String(one.value)}`)).sort());

/** Milliseconds before the value and before the key that leaves the cell, by the number of the value. */
const Paces: readonly (readonly [string, (index: number) => readonly [number, number]])[] = [
  ['no pauses', () => [0, 0]],
  ['a steady pace', () => [500, 500]],
  // The field is open and has the focus, so the arrow leaves it at once, and the next two values come while the table is still on its way.
  ['a pause before every third arrow', (index) => [0, index % 3 === 0 ? 1_200 : 0]],
];

for (const [name, pace] of Paces) {
  test(`typedSeriesHidden: every value of the series is saved, ${name}`, async ({ page }) => {
    test.setTimeout(240_000);
    await page.addInitScript(hiddenPage);
    const lost: string[] = [];
    for (let round = 0; round < 3; round += 1) {
      await page.goto('/_key-commit-gate/document?text=1&calc=1&latency=1000');
      const cellOf = (column: string, row: number) =>
        page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[aria-colindex="${column === 'QTY' ? '2' : '6'}"][data-rgrow="${String(row)}"]`).first();
      await expect(cellOf('QTY', 0)).toBeVisible({ timeout: 60_000 });
      await page.evaluate(() => {
        const stand = document.querySelector<HTMLElement>('[data-stand]');
        if (stand !== null) stand.style.width = '1200px';
      });
      await page.waitForTimeout(1_000);
      await page.evaluate(() => (window as unknown as { __hide: (next: boolean) => void }).__hide(true));
      for (const [index, [column, row, value, key]] of Values.entries()) {
        const [beforeValue, beforeKey] = pace(index);
        const box = await cellOf(column, row).boundingBox();
        if (box === null) throw new Error(`${column} of row ${String(row)} is not on the screen`);
        await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
        await page.waitForTimeout(beforeValue);
        await page.keyboard.press(value);
        await page.waitForTimeout(beforeKey);
        await page.keyboard.press(key);
      }
      await page.evaluate(() => (window as unknown as { __hide: (next: boolean) => void }).__hide(false));
      const want = Values.map(([column, row, value]) => `R${String(row + 1)}.${column}=${value}`).sort();
      await expect.poll(async () => (await sent(page)).length, { timeout: 20_000 }).toBeGreaterThanOrEqual(want.length).catch(() => undefined);
      const got = await sent(page);
      const missing = want.filter((one) => !got.includes(one));
      if (missing.length > 0) lost.push(`round ${String(round + 1)}: ${missing.join(', ')}`);
      for (const [column, row, value] of Values) await expect.soft(cellOf(column, row)).toHaveText(new RegExp(`^${value}`));
    }
    expect(lost, lost.join(' | ')).toEqual([]);
  });
}

import { mkdirSync } from 'node:fs';
import { expect, test, type Page } from '@playwright/test';

/**
 * fx-head-preview-raw-codes (owner 23.12): a long table shows its first rows while the rest is still loading (grey rows of the same height, read by
 * pages when they are in view: DESIGN-doc-server-paging). Before, a person then saw «7525» and «r0001»
 * in another layout, and the names seconds later. Here: no identifier and no row key is on the screen at ANY moment, and nothing moves when the
 * names and the rest of the table arrive - measured for every column header, the first rows, the toolbar, the line above the grid and what
 * stands below it. 1366 and 1600 px, light and dark, a table with row names and one without. The stand page has its server in the browser.
 */
const Shots = 'test-results/head-rows';
type Places = Record<string, readonly [number, number, number, number]>;

/** Every text of the grid from the first paint on; identifiers of the stand are 7525-7529 and r0001-r0400. */
async function watch(page: Page): Promise<void> {
  await page.addInitScript(() => {
    const store = window as unknown as { __codes: string[]; __first: number | null };
    store.__codes = [];
    store.__first = null;
    const look = (): void => {
      const grid = document.querySelector('revo-grid');
      if (grid !== null) {
        const text = Array.from(grid.querySelectorAll('.rgCell')).map((cell) => cell.textContent ?? '');
        if (store.__first === null && text.some((one) => one.trim() !== '')) store.__first = performance.now();
        for (const one of text) if (/^\s*(75\d\d|r0\d{3})\s*$/.test(one) && !store.__codes.includes(one)) store.__codes.push(one);
      }
      requestAnimationFrame(look);
    };
    requestAnimationFrame(look);
  });
}

async function places(page: Page): Promise<Places> {
  return page.evaluate(() => {
    const found: Record<string, readonly [number, number, number, number]> = {};
    const put = (name: string, element: Element | null | undefined): void => {
      if (element === null || element === undefined) return;
      const box = element.getBoundingClientRect();
      found[name] = [box.x, box.y, box.width, box.height].map((one) => Math.round(one * 10) / 10) as unknown as readonly [number, number, number, number];
    };
    put('toolbar', document.querySelector('[data-grid-toolbar]'));
    for (const button of Array.from(document.querySelectorAll('[data-grid-toolbar] button'))) put(`button ${(button.textContent ?? '').trim() || (button.getAttribute('aria-label') ?? 'filter')}`, button);
    put('line above the grid', document.querySelector('.ecr-grid-hintrow'));
    put('grid', document.querySelector('revo-grid'));
    for (const head of Array.from(document.querySelectorAll('revo-grid .rgHeaderCell'))) put(`header ${(head.textContent ?? '').trim()}`, head);
    for (const cell of Array.from(document.querySelectorAll('revo-grid revogr-data[type="rgRow"] .rgCell[data-rgrow="0"], revo-grid revogr-data[type="rgRow"] .rgCell[data-rgrow="12"]'))) {
      put(`cell ${String(cell.getAttribute('aria-colindex'))}/${String(cell.getAttribute('data-rgrow'))}`, cell);
    }
    const stand = document.querySelector('[data-stand]')?.getBoundingClientRect();
    if (stand !== undefined) found['end of the table'] = [0, Math.round(stand.bottom * 10) / 10, 0, 0];

    return found;
  });
}

function moved(before: Places, now: Places): string[] {
  const names = new Set([...Object.keys(before), ...Object.keys(now)]);

  return [...names].flatMap((name) => {
    const [a, b] = [before[name], now[name]];
    if (a === undefined || b === undefined) return [`${name}: ${a === undefined ? 'appears' : 'disappears'}`];

    return a.some((one, i) => Math.abs(one - (b[i] ?? 0)) > 0.5) ? [`${name}: ${a.join(',')} -> ${b.join(',')}`] : [];
  });
}

/** Cells of rows that are not read yet: the first page of the stand has ten rows, the eleventh and the next ones are grey for 2.5 s. */
const greyCells = (page: Page) => page.locator('revo-grid .ecr-cell-placeholder');

for (const kind of ['rows', 'names'] as const) {
  test(`headRowsNoJump: ${kind === 'rows' ? 'without' : 'with'} row names - no codes at any moment, nothing moves when the table arrives`, async ({ page }) => {
    test.setTimeout(180_000);
    mkdirSync(Shots, { recursive: true });
    await watch(page);
    const wrong: string[] = [];
    for (const width of [1366, 1600]) {
      for (const scheme of ['light', 'dark'] as const) {
        const where = `${kind} ${String(width)} ${scheme}`;
        await page.setViewportSize({ width, height: 900 });
        await page.emulateMedia({ colorScheme: scheme });
        await page.goto(`/_key-commit-gate/document?head=${kind}`);
        const grey = greyCells(page);
        await expect(page.locator('revo-grid revogr-data[type="rgRow"] .rgCell').first()).toBeVisible({ timeout: 60_000 });
        await expect(grey.first(), 'the first rows stand before the rest is here').toBeVisible();
        await page.waitForTimeout(250);
        const early = await places(page);
        await page.screenshot({ path: `${Shots}/${kind}-${String(width)}-${scheme}-1-first.png` });

        await expect(page.locator('revo-grid').getByText('North field').first()).toBeVisible({ timeout: 5_000 });
        await expect(grey.first(), 'the names do not wait for the rest').toBeVisible();
        const named = await places(page);
        await page.screenshot({ path: `${Shots}/${kind}-${String(width)}-${scheme}-2-names.png` });

        await expect(grey).toHaveCount(0, { timeout: 15_000 });
        await page.waitForTimeout(700);
        const whole = await places(page);
        await page.screenshot({ path: `${Shots}/${kind}-${String(width)}-${scheme}-3-whole.png` });

        expect(Object.keys(whole).length, 'parts measured').toBeGreaterThan(20);
        wrong.push(...moved(early, named).map((one) => `${where}, names: ${one}`), ...moved(named, whole).map((one) => `${where}, table: ${one}`));
        const seen = await page.evaluate(() => { const store = window as unknown as { __codes: string[]; __first: number | null }; return { codes: store.__codes, first: store.__first }; });
        wrong.push(...seen.codes.map((code) => `${where}: «${code}» was on the screen`));
        console.log(`[headRows] ${where}: first text ${String(Math.round(seen.first ?? -1))} ms`);
      }
    }
    expect(wrong, wrong.join('\n')).toEqual([]);
  });
}

const cell = (page: Page, column: number, row: number) =>
  page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="${String(column)}"][data-rgrow="${String(row)}"]`).first();
const sent = (page: Page): Promise<string> =>
  page.evaluate(() =>
    ((window as unknown as { __standPatches?: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[] }).__standPatches ?? [])
      .flatMap((row) => row.cells.map((one) => `${row.rowKey}.${one.columnCode}=${String(one.value)}`)).join(' '));

test('headRowsNoJump: what is done too early neither lands later nor gets lost silently; the place and the selection stay', async ({ page }) => {
  test.setTimeout(180_000);
  const grey = greyCells(page);
  const start = async (): Promise<void> => {
    await page.setViewportSize({ width: 1366, height: 900 });
    await page.goto('/_key-commit-gate/document?head=rows');
    await expect(cell(page, 2, 0)).toBeVisible({ timeout: 60_000 });
    await expect(grey.first()).toBeVisible();
  };
  const told = page.locator('.mantine-Notification-root');

  // Keys, Delete, a double click on rows that are still grey: nothing of it is there when the rows are, and it was said.
  await start();
  await cell(page, 2, 12).click();
  await page.keyboard.press('ArrowDown');
  await page.keyboard.type('xyz');
  await page.keyboard.press('Enter');
  await page.keyboard.press('Delete');
  await cell(page, 2, 15).dblclick();
  await expect(told.first()).toBeVisible();
  await expect(page.locator('.edit-input-wrapper')).toHaveCount(0);
  await expect(grey).toHaveCount(0, { timeout: 15_000 });
  await page.waitForTimeout(2_000);
  expect(await sent(page)).toBe('');

  // A paste right after an arrow, into a grey row: its row is read first, and it lands there and nowhere else, wherever the selection is by then.
  await start();
  await page.evaluate(() => navigator.clipboard.writeText('PASTED'));
  await cell(page, 2, 12).click();
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('Control+v');
  await page.waitForTimeout(400);
  await cell(page, 2, 0).click();
  await expect.poll(() => sent(page), { timeout: 15_000 }).toBe('r0014.NAME=PASTED');

  // Typing goes on across the moment of arrival: no tail of the word is entered.
  await start();
  await cell(page, 2, 12).click();
  for (let i = 0; i < 90 && (await grey.count()) > 0; i += 1) await page.keyboard.press('x', { delay: 40 });
  for (let i = 0; i < 6; i += 1) await page.keyboard.press('y', { delay: 40 });
  await page.keyboard.press('Enter');
  await page.waitForTimeout(2_000);
  expect(await sent(page)).toBe('');

  // The place and the selection stay, and then the very cell the person had chosen is edited.
  await start();
  const box = await page.locator('revo-grid').boundingBox();
  await page.mouse.move((box?.x ?? 0) + 300, (box?.y ?? 0) + 300);
  await page.mouse.wheel(0, 300);
  await page.waitForTimeout(300);
  const row = await page.locator('revo-grid').evaluate((grid) => Math.max(...Array.from(grid.querySelectorAll<HTMLElement>('revogr-data[type="rgRow"] .rgCell[data-rgrow]')).map((one) => Number(one.dataset['rgrow'])))) - 6;
  await cell(page, 2, row).click();
  await page.waitForTimeout(200);
  const before = await cell(page, 2, row).boundingBox();
  await expect(cell(page, 2, row), 'the selected row is still grey').toHaveClass(/ecr-cell-placeholder/);
  await expect(cell(page, 2, row)).not.toHaveClass(/ecr-cell-placeholder/, { timeout: 15_000 });
  await page.waitForTimeout(500);
  expect(await cell(page, 2, row).boundingBox()).toEqual(before);
  await page.keyboard.type('new');
  await page.keyboard.press('Enter');
  await expect.poll(() => sent(page), { timeout: 10_000 }).toBe(`r${String(row + 1).padStart(4, '0')}.NAME=new`);
});


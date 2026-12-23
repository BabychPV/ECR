import { expect, test, type Locator, type Page } from '@playwright/test';

/**
 * fx-click-right-after-enter: after Enter the grid waits ~70 ms and then steps one row down from the cell that has the focus AT THAT MOMENT.
 * A click in between was followed by that step: the value typed next went one row lower, or was lost.
 *
 * The rule: what is typed after a click goes into the clicked cell. Checked by the row key that went to the server, not by the place on the
 * screen: scrolled, filtered, with pinned columns, in the last row, after an arrow, on a slow machine. The stand page has its server in the browser.
 */
const Stand = '/_key-commit-gate/document';
/** 0 several times: the click comes before or after the editor has opened, by chance. */
const DelaysMs = [0, 0, 0, 0, 10, 30, 50, 70, 100];

async function open(page: Page, query = ''): Promise<void> {
  await page.goto(`${Stand}${query}`);
  await expect(page.locator('revo-grid revogr-data[type="rgRow"] .rgCell').first()).toBeVisible({ timeout: 30_000 });
  await page.waitForTimeout(500);
}

/** A cell by the header of its column (in whatever section it stands) and its place among the rows. */
async function cell(page: Page, header: string, row: number): Promise<Locator> {
  const column = await page.locator('revo-grid .rgHeaderCell[aria-colindex]', { hasText: new RegExp(`^${header}\\b`) }).first().getAttribute('aria-colindex');

  return page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[aria-colindex="${String(column)}"][data-rgrow="${String(row)}"]`).first();
}

const keyOf = async (page: Page, row: number): Promise<string> => (await (await cell(page, 'CODE', row)).innerText()).trim();

/** «Row.column=value» of everything that went to the server; read until two values are there and it has been quiet (a slow machine needs seconds). */
async function sent(page: Page): Promise<string[]> {
  let before = '';
  for (let quiet = 0, i = 0; quiet < 2 && i < 20; i += 1) {
    await page.waitForTimeout(700);
    const now = (await patches(page)).join(' ');
    quiet = now === before && (now.split(' ').length >= 2 || i >= 10) ? quiet + 1 : 0;
    before = now;
  }

  return patches(page);
}

const patches = (page: Page): Promise<string[]> =>
  page.evaluate(() =>
    ((window as unknown as { __standPatches?: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[] }).__standPatches ?? [])
      .flatMap((row) => row.cells.map((one) => `${row.rowKey}.${one.columnCode}=${String(one.value)}`)).sort());

interface Place { readonly column: string; readonly row: number }

/** 7 into `from`, Enter (or an arrow), a click on `to` after `delay`, 9, Enter; what is wrong, or nothing. */
async function round(page: Page, from: Place, to: Place, delay: number, key = 'Enter', typed = '7'): Promise<string | null> {
  const fromKey = await keyOf(page, from.row);
  const box = await (await cell(page, to.column, to.row)).boundingBox();
  await (await cell(page, from.column, from.row)).click();
  await page.waitForTimeout(400);
  // The cell the person clicks is the one under the pointer at the press: when Enter has already scrolled the table, another row is there.
  await page.evaluate(() => {
    const stand = window as unknown as { __standPatches: unknown[]; __pressedRow?: string };
    stand.__standPatches = [];
    document.addEventListener('mousedown', (event) => {
      const row = (event.target as Element).closest('.rgCell')?.getAttribute('data-rgrow') ?? '';
      const code = Array.from(document.querySelectorAll('revo-grid .rgHeaderCell[aria-colindex]')).find((one) => /^CODE\b/.test((one as HTMLElement).innerText.trim()))?.getAttribute('aria-colindex') ?? '';
      stand.__pressedRow = document.querySelector(`revo-grid revogr-data[type="rgRow"] .rgCell[aria-colindex="${code}"][data-rgrow="${row}"]`)?.textContent?.trim() ?? 'none';
    }, { capture: true, once: true });
  });
  if (box === null) throw new Error('the target cell is not on the screen');
  for (const digit of typed) await page.keyboard.press(digit);
  await page.keyboard.press(key);
  if (delay > 0) await page.waitForTimeout(delay);
  await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
  await page.keyboard.press('9');
  await page.keyboard.press('Enter');
  const got = (await sent(page)).join(' ');
  const toKey = await page.evaluate(() => (window as unknown as { __pressedRow?: string }).__pressedRow ?? 'none');
  const want = [`${fromKey}.${from.column}=${typed}`, `${toKey}.${to.column}=9`].sort().join(' ');

  return got === want ? null : `${String(delay)} ms: ${got || 'nothing'} instead of ${want}`;
}

async function allDelays(page: Page, query: string, prepare: (page: Page) => Promise<{ from: Place; to: Place }>, key?: string): Promise<void> {
  const wrong: string[] = [];
  for (const delay of DelaysMs) {
    await open(page, query);
    const { from, to } = await prepare(page);
    const problem = await round(page, from, to, delay, key);
    if (problem !== null) wrong.push(problem);
  }
  expect(wrong, wrong.join(' | ')).toEqual([]);
}

/** The last row that is whole inside the grid: Enter in it scrolls the table. */
async function lastWholeRow(page: Page): Promise<number> {
  return page.locator('revo-grid').first().evaluate((grid) => {
    const area = grid.querySelector('revogr-viewport-scroll.rgCol .vertical-inner, .rgCol .vertical-inner')?.getBoundingClientRect() ?? grid.getBoundingClientRect();
    const whole = Array.from(grid.querySelectorAll<HTMLElement>('revogr-data[type="rgRow"] .rgCell[data-rgrow]')).filter((one) => {
      const box = one.getBoundingClientRect();
      const top = document.elementFromPoint(box.left + 5, box.bottom - 2);

      return box.bottom <= Math.min(area.bottom, window.innerHeight) && top !== null && one.contains(top);
    });

    return Math.max(...whole.map((one) => Number(one.dataset['rgrow'])));
  });
}

test.describe('clickAfterEnter: what is typed after a click goes into the clicked cell', () => {
  test.setTimeout(400_000);

  test('a short table', async ({ page }) => {
    await allDelays(page, '', () => Promise.resolve({ from: { column: 'QTY', row: 0 }, to: { column: 'QTY', row: 4 } }));
  });

  test('Enter in the last visible row scrolls the table', async ({ page }) => {
    await allDelays(page, '?big=200x20', async () => {
      const last = await lastWholeRow(page);
      expect(last).toBeGreaterThan(6);

      return { from: { column: 'QTY', row: last }, to: { column: 'QTY', row: last - 4 } };
    });
  });

  test('a filtered table', async ({ page }) => {
    await allDelays(page, '?big=200x20', async () => {
      // The page remembers the filter: from the second round on it is there, and a column with a condition is not offered again.
      if ((await page.locator('[data-tq-clear]').count()) === 0) {
        await page.locator('[data-tq-add]').first().click();
        await page.locator('[data-tq-column="D1"]').click();
        await page.locator('select[data-tq-operator], [data-tq-operator] select').first().selectOption('gt');
        await page.locator('input[data-tq-value], [data-tq-value] input').first().fill('50');
        await page.locator('[data-tq-apply]').click();
      }
      await expect(page.locator('[data-tq-clear]').first()).toBeVisible();
      await page.waitForTimeout(500);
      expect(await keyOf(page, 0), 'the first row shown is not the first row of the table').not.toBe('R1');

      return { from: { column: 'D2', row: 1 }, to: { column: 'D2', row: 5 } };
    });
  });

  test('from the scrolled part into a pinned column', async ({ page }) => {
    await allDelays(page, '?big=200x20', async () => {
      const select = page.locator('[data-frozen-columns] select');
      if (!(await select.isVisible())) await page.locator('[data-grid-view-menu]').first().click();
      await select.selectOption('2');
      await page.keyboard.press('Escape');
      await page.waitForTimeout(500);
      await expect(page.locator('revo-grid revogr-data[type="rgRow"][col-type="colPinStart"] .rgCell').first()).toBeVisible();

      return { from: { column: 'D1', row: 1 }, to: { column: 'QTY', row: 5 } };
    });
  });

  test('a click on the last row: the step would leave for the totals row', async ({ page }) => {
    await allDelays(page, '', () => Promise.resolve({ from: { column: 'QTY', row: 1 }, to: { column: 'QTY', row: 7 } }));
  });

  test('after an arrow instead of Enter', async ({ page }) => {
    await allDelays(page, '', () => Promise.resolve({ from: { column: 'QTY', row: 0 }, to: { column: 'QTY', row: 4 } }), 'ArrowDown');
  });

  for (const key of ['ArrowDown', 'Tab', 'Enter']) {
    test(`two digits, ${key} and at once a click on a cell that has a value`, async ({ page }) => {
      const wrong: string[] = [];
      for (let i = 0; i < 6; i += 1) {
        await open(page, '?big=200x20');
        const problem = await round(page, { column: 'QTY', row: 1 }, { column: 'QTY', row: 5 }, 0, key, '75');
        if (problem !== null) wrong.push(problem);
      }
      expect(wrong, wrong.join(' | ')).toEqual([]);
    });
  }

  test('a refused number and at once a click: nothing of it is saved, the reason is said, the click is carried out', async ({ page }) => {
    const wrong: string[] = [];
    for (const typed of ['ab', '1e400', '1234567890123456']) {
      for (const key of ['', 'ArrowDown']) {
        await open(page, '?big=200x20');
        await (await cell(page, 'QTY', 1)).click();
        await page.waitForTimeout(400);
        const box = await (await cell(page, 'QTY', 5)).boundingBox();
        if (box === null) throw new Error('the target cell is not on the screen');
        for (const one of typed) await page.keyboard.press(one);
        if (key !== '') await page.keyboard.press(key);
        await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
        await page.keyboard.press('9');
        await page.keyboard.press('Enter');
        // At once: the message goes away by itself before the saved values have settled.
        const told = await page.locator('.mantine-Notification-root', { hasText: 'numberInput' }).first().waitFor({ timeout: 3_000 }).then(() => true, () => false);
        const got = (await sent(page)).join(' ');
        if (got !== 'R6.QTY=9' || !told) wrong.push(`${typed} ${key}: ${got || 'nothing'}${told ? '' : ', without a word'}`);
      }
    }
    expect(wrong, wrong.join(' | ')).toEqual([]);
  });

  test('a value that has to be confirmed and at once a click: it is asked for the whole value, and it goes where it was typed', async ({ page }) => {
    const wrong: string[] = [];
    for (const key of ['', '', 'ArrowDown', 'Tab']) {
      await open(page, '?big=200x20&confirm=1');
      await (await cell(page, 'QTY', 1)).click();
      await page.waitForTimeout(400);
      const box = await (await cell(page, 'QTY', 5)).boundingBox();
      if (box === null) throw new Error('the target cell is not on the screen');
      await page.keyboard.press('7');
      await page.keyboard.press('5');
      if (key !== '') await page.keyboard.press(key);
      await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
      const dialog = page.getByRole('dialog');
      await expect(dialog).toBeVisible({ timeout: 10_000 });
      await page.waitForTimeout(500);
      const early = (await patches(page)).join(' ');
      await dialog.getByRole('button', { name: /confirmProceed/ }).click();
      await expect(dialog).toHaveCount(0);
      const got = (await sent(page)).join(' ');
      if (early !== '' || got !== 'R2.QTY=75') wrong.push(`${key}: before the answer «${early}», after it «${got}»`);
    }
    expect(wrong, wrong.join(' | ')).toEqual([]);
  });

  for (const place of ['a column header', 'a button above the table'] as const) test(`two digits and at once a click on ${place}: the whole value or a word, never a part of it`, async ({ page }) => {
    const wrong: string[] = [];
    for (let i = 0; i < 6; i += 1) {
      await open(page, '?big=200x20');
      await (await cell(page, 'QTY', 1)).click();
      await page.waitForTimeout(400);
      const aim = place === 'a column header' ? page.locator('revo-grid .rgHeaderCell[aria-colindex]', { hasText: /^D2\b/ }) : page.locator('[data-tq-add]');
      const box = await aim.first().boundingBox();
      if (box === null) throw new Error(`${place} is not on the screen`);
      await page.keyboard.press('7');
      await page.keyboard.press('5');
      await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
      await page.waitForTimeout(2_500);
      const got = (await patches(page)).join(' ');
      const field = page.locator('.edit-input-wrapper input');
      const inField = (await field.count()) > 0 ? await field.first().inputValue() : '';
      const told = (await page.locator('.mantine-Notification-root').count()) > 0;
      if (!((got === 'R2.QTY=75') || (got === '' && (inField === '75' || told)))) wrong.push(`${got || 'nothing'}, field «${inField}»${told ? ', told' : ''}`);
    }
    expect(wrong, wrong.join(' | ')).toEqual([]);
  });

  test('on a machine four times slower', async ({ page }) => {
    const cdp = await page.context().newCDPSession(page);
    await cdp.send('Emulation.setCPUThrottlingRate', { rate: 4 });
    await allDelays(page, '', () => Promise.resolve({ from: { column: 'QTY', row: 0 }, to: { column: 'QTY', row: 4 } }));
  });

  test('a paste asked for before the click does not go into the clicked cell', async ({ page, context }) => {
    await context.grantPermissions(['clipboard-read', 'clipboard-write']);
    const wrong: string[] = [];
    for (const delay of [0, 10, 30]) {
      await open(page);
      const box = await (await cell(page, 'QTY', 4)).boundingBox();
      if (box === null) throw new Error('the target cell is not on the screen');
      await (await cell(page, 'QTY', 0)).click();
      await page.waitForTimeout(400);
      await page.evaluate(() => navigator.clipboard.writeText('41\n42'));
      await page.keyboard.press('7');
      await page.keyboard.press('Enter');
      await page.keyboard.press('Control+v');
      if (delay > 0) await page.waitForTimeout(delay);
      await page.mouse.click(box.x + box.width / 2, box.y + box.height / 2);
      const got = (await sent(page)).filter((one) => /^R[5-8]\./.test(one));
      if (got.length > 0) wrong.push(`${String(delay)} ms: ${got.join(' ')}`);
    }
    expect(wrong, wrong.join(' | ')).toEqual([]);
  });

  test('without a click nothing changes: Enter steps down', async ({ page }) => {
    await open(page);
    await (await cell(page, 'QTY', 0)).click();
    await page.waitForTimeout(400);
    for (const key of ['7', 'Enter', '9', 'Enter']) await page.keyboard.press(key);
    expect(await sent(page)).toEqual(['R1.QTY=7', 'R2.QTY=9']);
  });
});

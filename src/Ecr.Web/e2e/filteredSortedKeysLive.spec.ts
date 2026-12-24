import { expect, test, type Page } from '@playwright/test';

/**
 * fx-enter-type-lost: in a table that is filtered AND sorted the keyboard left the grid after Enter, and Ctrl+Z did nothing. The rule, as without a
 * filter: after Enter the cell below is selected and the grid has the keyboard - arrows, typing and Ctrl+Z work at once, also when the edited row no
 * longer matches the filter or belongs to another place. Real keys; checked by what went to the server of the stand page.
 */
const Stand = '/_key-commit-gate/document?big=200x20';

const shown = (page: Page, row: number, column: string) => page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[aria-colindex="${column}"][data-rgrow="${String(row)}"]`).first();
/** The place in the whole table: the pinned columns are counted in a section of their own. */
const column = async (page: Page, header: string): Promise<string> =>
  String(await page.locator('revo-grid .rgHeaderCell[aria-colindex]', { hasText: new RegExp(`^${header}\\b`) }).first().getAttribute('aria-colindex'));
const sent = (page: Page): Promise<string[]> =>
  page.evaluate(() =>
    ((window as unknown as { __standPatches?: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[] }).__standPatches ?? [])
      .flatMap((row) => row.cells.map((one) => `${row.rowKey}.${one.columnCode}=${String(one.value)}`)));
const keyboardIn = (page: Page): Promise<string> =>
  page.evaluate(() => {
    const active = document.activeElement;
    const focus = document.querySelector('revo-grid revogr-focus:not(.focused-rgRow)') !== null || document.querySelector('revo-grid revogr-focus') !== null;

    return `${active === null ? 'nothing' : active.closest('revo-grid') !== null ? 'the grid' : active.tagName.toLowerCase()}, a cell is ${focus ? 'selected' : 'NOT selected'}`;
  });

/** Filter D1 > 10 and sort by D2 (one click on the header). */
async function arrange(page: Page): Promise<void> {
  await page.goto(Stand);
  await expect(shown(page, 0, '1')).toBeVisible({ timeout: 60_000 });
  await page.waitForTimeout(500);
  if ((await page.locator('[data-tq-clear]').count()) === 0) {
    await page.locator('[data-tq-add]').first().click();
    await page.locator('[data-tq-column="D1"]').click();
    await page.locator('select[data-tq-operator], [data-tq-operator] select').first().selectOption('gt');
    await page.locator('input[data-tq-value], [data-tq-value] input').first().fill('10');
    await page.locator('[data-tq-apply]').click();
    await expect(page.locator('[data-tq-clear]').first()).toBeVisible();
    await page.locator('revo-grid .rgHeaderCell', { hasText: /^D2\b/ }).first().click();
  }
  await expect(page.locator('revo-grid .rgHeaderCell[aria-sort]')).toHaveCount(1);
  await page.waitForTimeout(700);
}

interface Case { readonly name: string; readonly header: string; readonly values: readonly string[] }
const cases: readonly Case[] = [
  { name: 'the edited row keeps its place (another column)', header: 'QTY', values: ['11', '12', '13', '14', '15'] },
  { name: 'the edited row belongs to another place (the sorted column)', header: 'D2', values: ['901', '3', '902', '4', '903'] },
  { name: 'the edited row no longer matches (the filtered column)', header: 'D1', values: ['1', '2', '3', '4', '5'] },
];

for (const one of cases) {
  for (const pause of [0, 900]) {
    test(`filteredSortedKeys: ${one.name}, ${pause === 0 ? 'five values without a pause' : 'a second between them'}`, async ({ page }) => {
      test.setTimeout(180_000);
      await arrange(page);
      const [code, col] = [await column(page, 'CODE'), await column(page, one.header)];
      const rows: string[] = [];
      for (let row = 1; row <= 6; row += 1) rows.push((await shown(page, row, code).innerText()).trim());
      const wrong: string[] = [];
      await shown(page, 1, col).click();
      await page.waitForTimeout(400);
      for (const value of one.values) {
        for (const key of value) await page.keyboard.press(key);
        await page.keyboard.press('Enter');
        if (pause > 0) {
          await page.waitForTimeout(pause);
          const where = await keyboardIn(page);
          if (where.includes('NOT') || !/^(the grid|body)/.test(where)) wrong.push(`after ${value}: ${where}`);
          console.log(`[filteredSortedKeys] ${one.name}: after ${value}: ${where}`);
        }
      }
      await page.waitForTimeout(1_500);
      const want = one.values.map((value, i) => `${rows[i] ?? '?'}.${one.header}=${value}`);
      const got = await sent(page);
      for (const value of want) if (!got.includes(value)) wrong.push(`missing ${value}`);

      // An arrow up and a number: the row above the current one, here the last one typed into.
      await page.keyboard.press('ArrowUp');
      await page.waitForTimeout(300);
      await page.keyboard.press('7');
      await page.keyboard.press('Enter');
      await page.waitForTimeout(1_200);
      if (!(await sent(page)).includes(`${rows[4] ?? '?'}.${one.header}=7`)) wrong.push(`after an arrow: ${(await sent(page)).slice(-2).join(' ')} instead of ${rows[4] ?? '?'}=7`);
      const count = (await sent(page)).length;
      await page.keyboard.press('Control+z');
      let undone: string[] = [];
      for (let i = 0; i < 20 && undone.length === 0; i += 1) {
        await page.waitForTimeout(300);
        undone = (await sent(page)).slice(count);
      }
      if (undone.at(-1) !== want[4]) wrong.push(`Ctrl+Z: ${undone.join(' ') || 'nothing'} instead of ${want[4] ?? ''}`);
      expect(wrong, wrong.join('\n')).toEqual([]);
    });
  }
}

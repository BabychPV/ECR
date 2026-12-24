import { expect, test, type Locator, type Page, type TestInfo } from '@playwright/test';
import { cellOf, clipboardText, openScene, openWorld, type World } from './gridWorld';

/** Findings of a tester over the grid, in the real grid and a real browser with made-up tables (`gridWorld.ts`): no stand is needed. */
test.setTimeout(180_000);

/** Kept with the run, at the two widths people work at. */
async function pictures(page: Page, info: TestInfo, name: string): Promise<void> {
  for (const width of [1366, 1600]) {
    await page.setViewportSize({ width, height: 700 });
    await page.waitForTimeout(300);
    await page.screenshot({ path: info.outputPath(`${name}-${String(width)}.png`) });
  }
}

const cut = (cell: Locator): Promise<boolean> =>
  cell.evaluate((element) => [element, ...element.querySelectorAll('*')].some((one) => one.scrollWidth > one.clientWidth + 1 && getComputedStyle(one).display !== 'inline'));

const wells: World = {
  columns: [
    { code: 'NO', header: 'No', dataType: 'Int', widthPx: 46 },
    { code: 'NAME', header: 'Name', dataType: 'String', widthPx: 200 },
    { code: 'QTY', header: 'Quantity', dataType: 'Decimal', scale: 2 },
  ],
  rows: Array.from({ length: 12_345 }, (_, i) => ({ cells: { NO: i + 1, NAME: `Well ${String(i + 1)}`, QTY: String(i % 7) } })),
  pageRows: 400,
  pageDelayMs: 1_500,
};
/** Another template: rows with names, the number is a whole decimal, the table is short of a page. */
const pumps: World = {
  columns: [
    { code: 'SEQ', header: '#', dataType: 'Decimal', scale: 0, widthPx: 40 },
    { code: 'NOTE', header: 'Note', dataType: 'String' },
  ],
  rows: Array.from({ length: 1_200 }, (_, i) => ({ label: `Pump ${String(i + 1)}`, cells: { SEQ: i + 1, NOTE: 'in use' } })),
};

test('the number of a row can be read at any number of rows', async ({ page }, info) => {
  const { grid } = await openWorld(page, wells);
  await cellOf(grid, 1, 0).click();
  await page.keyboard.press('Control+End');
  const last = cellOf(grid, 0, 12_344);
  await expect(last).toContainText('12,345', { timeout: 20_000 });
  expect(await cut(last)).toBe(false);
  await pictures(page, info, '2-row-numbers');
});

test('the number of a row in a table with row names', async ({ page }) => {
  const { grid } = await openWorld(page, pumps);
  await cellOf(grid, 1, 0).click();
  await page.keyboard.press('Control+End');
  const last = grid.locator('.rgCell[data-rgrow="1199"]').filter({ hasText: '1,200' }).first();
  await expect(last).toBeVisible();
  expect(await cut(last)).toBe(false);
});

test('a jump into the middle of a long table: rows on their way are seen at once', async ({ page }, info) => {
  const { grid } = await openWorld(page, wells);
  await cellOf(grid, 1, 0).click();
  await page.keyboard.press('Control+End');
  const waiting = cellOf(grid, 1, 12_340);
  await expect(waiting).toHaveClass(/ecr-cell-placeholder/, { timeout: 1_000 });
  // A bar where the text will stand: it is a row on its way, not an empty grey field.
  expect(await waiting.evaluate((cell) => getComputedStyle(cell, '::after').content)).not.toBe('none');
  await page.screenshot({ path: info.outputPath('10-rows-on-their-way-1366.png') });
  await expect(waiting).toHaveText('Well 12341', { timeout: 20_000 });
  await expect(waiting).not.toHaveClass(/ecr-cell-placeholder/);
  await page.setViewportSize({ width: 1600, height: 700 });
  await cellOf(grid, 1, 12_340).click();
  await page.locator('revogr-scroll-virtual.vertical, revogr-scroll-virtual').first().evaluate((bar) => { bar.scrollTop = bar.scrollHeight / 2; });
  await page.waitForTimeout(150);
  await page.screenshot({ path: info.outputPath('10-rows-on-their-way-1600.png') });
});

const year: World = {
  columns: ['January', 'February', 'March'].flatMap((_, i) => ['Plan', 'Fact'].map((header) => ({ code: `${header}${String(i + 1)}`, header, dataType: 'Decimal', scale: 1, headerGroupId: i + 1 }))),
  headerGroups: ['January', 'February', 'March'].map((label, i) => ({ id: i + 1, code: `M${String(i + 1)}`, parentId: null, ordinal: i, label })),
  rows: [{ label: 'Boiler', cells: { Plan1: '1', Fact2: '3' } }, { label: 'Turbine', cells: { Plan1: '2', Fact2: '4' } }],
};

test('columns of one name: the filter says which month it is', async ({ page }, info) => {
  await openWorld(page, year);
  await page.locator('[data-tq-add]').click();
  await expect(page.locator('[data-tq-column]')).toHaveText(['Plan · January', 'Fact · January', 'Plan · February', 'Fact · February', 'Plan · March', 'Fact · March']);
  await pictures(page, info, '3-filter-columns');
});

for (const [language, whole] of [['en', 'Colour: whole column'], ['ru', 'Цвет: весь столбец'], ['kz', 'Түс: бүкіл баған']] as const) {
  test(`${language}: «whole column» says that it is about the colour, a copy takes what is selected`, async ({ page }, info) => {
    const { grid } = await openWorld(page, year, language);
    const scope = page.getByTestId('cell-color-scope');
    await cellOf(grid, 0, 0).click();
    await scope.selectOption('column');
    expect(await scope.evaluate((select: HTMLSelectElement) => select.selectedOptions[0]?.textContent)).toBe(whole);
    await cellOf(grid, 0, 0).click();
    await page.keyboard.press('Control+c');
    await expect.poll(() => clipboardText(page)).toBe('1\n');
    if (language === 'en') await pictures(page, info, '6-colour-scope');
  });
}

test('permit type: a badge of «Used as» is never cut', async ({ page }, info) => {
  await openScene(page, 'usedAs');
  const badges = page.locator('.ph-tag');
  await expect(badges.first()).toBeVisible();
  for (const badge of await badges.all()) {
    expect(await badge.evaluate((element) => {
      const own = element.getBoundingClientRect();
      const cell = element.closest('td')?.getBoundingClientRect();

      return element.scrollWidth <= element.clientWidth + 1 && cell !== undefined && own.right <= cell.right + 1 && own.bottom <= cell.bottom + 1;
    })).toBe(true);
  }
  await pictures(page, info, '4-used-as');
});

for (const language of ['en', 'ru', 'kz'] as const) {
  test(`${language}: the rows and tables of a permit stand on one line`, async ({ page }, info) => {
    await openScene(page, 'permits', language);
    const cells = page.locator('tbody tr td:nth-child(4)');
    await expect(cells.first()).toBeVisible();
    for (const cell of await cells.all()) {
      expect.soft(await cell.evaluate((element) => {
        const range = document.createRange();
        range.selectNodeContents(element);

        return new Set([...range.getClientRects()].map((r) => Math.round(r.top))).size;
      }), await cell.innerText()).toBe(1);
    }
    await pictures(page, info, `j8-permits-${language}`);
  });
}

for (const language of ['en', 'ru', 'kz'] as const) {
  test(`${language}: a finished file covers no button, and removing a field asks first`, async ({ page }, info) => {
    await openScene(page, 'readyFile', language);
    const file = page.getByTestId('ready-file');
    await expect(file).toBeVisible();
    const box = (await file.boundingBox())!;
    for (const button of await page.locator('button.mantine-Button-root').all()) {
      const own = (await button.boundingBox())!;
      expect(own.y + own.height <= box.y || own.y >= box.y + box.height).toBe(true);
      await button.click({ timeout: 2_000 });
    }
    await pictures(page, info, `5-ready-file-${language}`);

    await openScene(page, 'removeField', language);
    await page.getByRole('button', { name: /…$/ }).last().click();
    const asked = page.getByRole('dialog');
    await expect(asked).toBeVisible();
    await expect(asked).toContainText('Place of work');
    await pictures(page, info, `j5-remove-field-${language}`);
  });
}

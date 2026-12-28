import { expect, test, type Page } from '@playwright/test';
import { openDocument, type DocumentWorld } from './documentWorld';
import { cellOf } from './gridWorld';

/**
 * A panel or a menu of the page of a document whose file does not come: it says so in its place. The table stays, with the number that was typed and is
 * still on its way to the server, and the number is saved. The real page in a real browser with made-up data (`documentWorld.ts`): no stand is needed.
 */
test.setTimeout(240_000);

const world: DocumentWorld = {
  sheet: { en: 'Fuel', ru: 'Топливо', kz: 'Отын' },
  table: { en: 'Fuel of boilers', ru: 'Топливо котлов', kz: 'Қазандықтар отыны' },
  year: false,
  columns: [{ code: 'NAME', header: 'Boiler', dataType: 'String' }, { code: 'QTY', header: 'Quantity', dataType: 'Decimal', scale: 1 }],
  rows: Array.from({ length: 10 }, (_, i) => ({ cells: { NAME: `Boiler ${String(i + 1)}`, QTY: String(i) } })),
};

/** The file of a part does not come until the returned function is called. */
async function block(page: Page, file: RegExp): Promise<() => Promise<void>> {
  await page.route(file, (route) => route.abort('failed'));

  return () => page.unroute(file);
}

test('documentPartNotLoaded: a number typed and not yet saved outlives a panel and a menu that were not loaded, and is saved', async ({ page }, info) => {
  await page.setViewportSize({ width: 1600, height: 900 });
  const grid = await openDocument(page, world, 'en');
  const cell = cellOf(grid, 1, 0);
  await expect(cell).toBeVisible();

  // The answer to the save is held back: until it comes, the number lives only in the page.
  const asked: string[] = [];
  let release: () => void = () => undefined;
  const held = new Promise<void>((resolve) => { release = resolve; });
  await page.route(/\/api\/v1\/documents\/\d+\/cells$/, async (route) => {
    if (route.request().method() === 'PATCH') {
      asked.push(route.request().postData() ?? '');
      await held;
    }
    await route.fallback();
  });
  const panelBack = await block(page, /\/RowCalculationSection/);
  const menuBack = await block(page, /\/GridViewMenu/);

  await cell.click();
  await page.keyboard.type('77', { delay: 60 });
  await page.keyboard.press('Enter');
  await expect(cell).toContainText('77');

  // The panel: the tab about the chosen cell.
  await cell.click();
  await page.locator('[data-inspector-issues]').first().click();
  const aside = page.getByRole('complementary');
  await aside.getByRole('tab', { name: /Info/ }).click();
  await expect(aside.locator('[data-part-not-loaded]')).toBeVisible({ timeout: 15_000 });
  await expect(cell, 'beside the panel that was not loaded').toContainText('77');
  // The menu over the table.
  await page.locator('[data-grid-view-menu]').first().click();
  const menu = page.locator('[data-grid-view-dropdown] [data-part-not-loaded]');
  await expect(menu).toBeVisible({ timeout: 15_000 });
  await expect(cell, 'under the menu that was not loaded').toContainText('77');
  await page.screenshot({ path: info.outputPath('not-loaded.png') });

  await menuBack();
  await menu.click();
  await expect(menu).toHaveCount(0);
  await expect(page.locator('[data-frozen-columns]')).toBeVisible();
  await page.keyboard.press('Escape');
  await panelBack();
  await aside.locator('[data-part-not-loaded]').getByRole('button').click();
  await expect(aside.locator('[data-part-not-loaded]')).toHaveCount(0);

  release();
  await expect.poll(() => asked.join(' '), { timeout: 30_000 }).toContain('77');
  await page.waitForTimeout(1_000);
  await expect(cell).toContainText('77');
  await expect(page.getByTestId('render-error-screen')).toHaveCount(0);
  // Read again from the server, which has it now.
  await page.reload();
  await expect(cell).toContainText('77', { timeout: 60_000 });
});

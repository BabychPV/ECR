import { expect, test, type Locator, type Page } from '@playwright/test';
import { openDocument, type DocumentWorld } from './documentWorld';
import { seedTexts, WorldDocument } from './gridWorld';

/**
 * F323: a window that opens at a button is never taller than the free place beside it. The list of the cell markers was: its last lines lay below the
 * edge of a 768 px window. The real page of a document in a real browser with made-up data (`documentWorld.ts`): no stand is needed.
 */
test.setTimeout(300_000);

const world: DocumentWorld = {
  sheet: { en: 'Fuel', ru: 'Топливо', kz: 'Отын' },
  table: { en: 'Fuel of boilers', ru: 'Топливо котлов', kz: 'Қазандықтар отыны' },
  year: false,
  columns: [
    { code: 'NAME', header: 'Boiler', dataType: 'String' },
    { code: 'QTY', header: 'Quantity', dataType: 'Decimal', scale: 1, isRequired: true },
    { code: 'HOURS', header: 'Hours', dataType: 'Decimal', scale: 1, isRequired: true },
  ],
  rows: Array.from({ length: 40 }, (_, i) => ({ cells: { NAME: `Boiler ${String(i + 1)}` } })),
};

const Sizes = [{ width: 1366, height: 768 }, { width: 1600, height: 900 }] as const;
/** The places the help stands in: the bar of a table, the full screen, all tables of a sheet. */
const Places = { table: '', full: '&full=1', all: '&view=all' } as const;

interface Edges { readonly top: number; readonly bottom: number; readonly window: number }

const edges = (one: Locator): Promise<Edges> =>
  one.evaluate((element) => {
    const { top, bottom } = element.getBoundingClientRect();

    return { top: Math.round(top), bottom: Math.round(bottom), window: window.innerHeight };
  });
/** The line can be read: it is inside the window, and nothing lies over it or cuts it off. */
const readable = (line: Locator): Promise<boolean> =>
  line.evaluate((element) => {
    const box = element.getBoundingClientRect();
    const seen = (y: number): boolean => {
      const at = document.elementFromPoint(box.left + box.width / 2, y);

      return at !== null && (element.contains(at) || at.contains(element)) && at.closest('[role="dialog"]') !== null;
    };

    return box.top >= 0 && box.bottom <= window.innerHeight && seen(box.top + 2) && seen(box.bottom - 2);
  });

async function wheelOver(page: Page, dropdown: Locator, down: number): Promise<void> {
  const box = await dropdown.boundingBox();
  if (box === null) throw new Error('closed');
  const height = page.viewportSize()?.height ?? 0;
  await page.mouse.move(box.x + box.width / 2, (Math.max(box.y, 0) + Math.min(box.y + box.height, height)) / 2);
  await page.mouse.wheel(0, down);
  await page.waitForTimeout(400);
}

for (const language of ['en', 'ru', 'kz'] as const) {
  test(`help fits the window: cell markers, ${language}`, async ({ page }, info) => {
    const title = seedTexts(language)['grid.legend.title'] ?? '';
    await openDocument(page, world, language);
    const facts: string[] = [];
    for (const size of Sizes) {
      await page.setViewportSize(size);
      for (const [place, address] of Object.entries(Places)) {
        await page.goto(`/documents/${String(WorldDocument)}?periodKey=202601${address}`);
        await expect(page.locator('revo-grid').first().locator('.rgCell').first()).toBeVisible({ timeout: 60_000 });
        const button = page.locator('[data-grid-legend]').first();
        const dropdown = page.getByRole('dialog', { name: title });
        const lines = dropdown.locator('.ecr-legend-row');
        const where = `${language} ${String(size.width)}x${String(size.height)} ${place}`;

        await button.click();
        await expect(lines.last()).toBeAttached();
        await expect(dropdown).toHaveCSS('opacity', '1');
        await page.waitForTimeout(300);
        await page.screenshot({ path: info.outputPath(`legend-${where.replaceAll(' ', '-')}.png`) });
        const box = await edges(dropdown);
        await wheelOver(page, dropdown, 3_000);
        const wheelLast = await dropdown.isVisible() && await readable(lines.last());
        await wheelOver(page, dropdown, -3_000).catch(() => undefined);
        const wheelFirst = await dropdown.isVisible() && await readable(lines.first());

        await page.keyboard.press('Escape');
        await expect(dropdown).toBeHidden();
        await button.focus();
        await page.keyboard.press('Enter');
        await expect(dropdown).toHaveCSS('opacity', '1');
        const focus = await page.evaluate(() => document.activeElement?.outerHTML.slice(0, 90) ?? '');
        await page.keyboard.press('End');
        await page.waitForTimeout(400);
        let keyLast = await dropdown.isVisible() && await readable(lines.last());
        if (!keyLast) {
          await page.keyboard.press('Tab');
          await page.keyboard.press('End');
          await page.waitForTimeout(400);
          keyLast = await dropdown.isVisible() && await readable(lines.last());
        }
        await page.keyboard.press('Escape');
        const fits = box.top >= 0 && box.bottom <= box.window;
        facts.push(`${where}: ${JSON.stringify(box)} fits=${String(fits)} wheelLast=${String(wheelLast)} wheelFirst=${String(wheelFirst)} keyLast=${String(keyLast)} focus=${focus}`);
        expect.soft({ fits, wheelLast, wheelFirst, keyLast }, where).toEqual({ fits: true, wheelLast: true, wheelFirst: true, keyLast: true });
      }
    }
    console.log(facts.join('\n'));
  });
}

test('help fits the window: the other windows of the table', async ({ page }, info) => {
  await openDocument(page, world, 'ru');
  for (const size of Sizes) {
    await page.setViewportSize(size);
    for (const [name, target] of Object.entries({ keys: '[data-grid-key-help]', view: '[data-grid-view-menu]', filter: '[data-tq-add]', required: '[data-needs-input-count]' })) {
      await page.goto(`/documents/${String(WorldDocument)}?periodKey=202601`);
      await expect(page.locator('revo-grid').first().locator('.rgCell').first()).toBeVisible({ timeout: 60_000 });
      await page.locator(target).first().click();
      const dropdown = page.locator('.mantine-Popover-dropdown:visible').last();
      await expect(dropdown).toHaveCSS('opacity', '1');
      await page.waitForTimeout(500);
      const box = await edges(dropdown);
      await page.screenshot({ path: info.outputPath(`${name}-${String(size.width)}.png`) });
      console.log(`${name} ${String(size.width)}x${String(size.height)}: ${JSON.stringify(box)}`);
      expect.soft(box.top >= 0 && box.bottom <= box.window, `${name} ${String(size.width)}: ${JSON.stringify(box)}`).toBe(true);
    }
  }
});

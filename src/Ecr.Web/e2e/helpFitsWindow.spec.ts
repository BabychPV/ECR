import { expect, test, type Locator, type Page } from '@playwright/test';
import { openDocument, type DocumentWorld } from './documentWorld';
import { WorldDocument } from './gridWorld';

/**
 * F323: a window that opens at a button is never taller than the free place beside it, and every line of it can be reached with the wheel and with
 * the keyboard. At full screen it could not: the button stands still there, so the window went along with the page that was scrolled to
 * reach its end. The real page of a document in a real browser with made-up data (`documentWorld.ts`): no stand is needed.
 */
test.setTimeout(600_000);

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

/** 1366x650: what the bars of a browser leave to the page on a screen of 1366x768. */
const Sizes = [{ width: 1366, height: 650 }, { width: 1366, height: 768 }, { width: 1600, height: 900 }] as const;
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

/** What opens at a button, its button and its lines. */
const Windows = {
  markers: { button: '[data-grid-legend]', lines: '.ecr-legend-row' },
  keys: { button: '[data-grid-key-help]', lines: '.ecr-keyhint-row' },
  required: { button: '[data-needs-input-count]', lines: '[data-needs-input-link]' },
} as const;

for (const language of ['en', 'ru', 'kz'] as const) {
  test(`help fits the window: every line can be read, ${language}`, async ({ page }, info) => {
    await openDocument(page, world, language);
    const facts: string[] = [];
    for (const size of Sizes) {
      await page.setViewportSize(size);
      for (const [place, address] of Object.entries(Places)) {
        for (const [name, { button: at, lines: of }] of Object.entries(Windows)) {
          await page.goto(`/documents/${String(WorldDocument)}?periodKey=202601${address}`);
          await expect(page.locator('revo-grid').first().locator('.rgCell').first()).toBeVisible({ timeout: 60_000 });
          const button = page.locator(at).first();
          const dropdown = page.locator('.mantine-Popover-dropdown').filter({ has: page.locator(of) });
          const lines = dropdown.locator(of);
          const where = `${language} ${String(size.width)}x${String(size.height)} ${place} ${name}`;

          await button.click();
          await expect(lines.last()).toBeAttached();
          await expect(dropdown).toHaveCSS('opacity', '1');
          await page.waitForTimeout(300);
          await page.screenshot({ path: info.outputPath(`${where.replaceAll(' ', '-')}.png`) });
          const box = await edges(dropdown);
          await wheelOver(page, dropdown, 5_000);
          const wheelLast = await dropdown.isVisible() && await readable(lines.last());
          await page.screenshot({ path: info.outputPath(`${where.replaceAll(' ', '-')}-end.png`) });
          await wheelOver(page, dropdown, -5_000).catch(() => undefined);
          const wheelFirst = await dropdown.isVisible() && await readable(lines.first());

          await page.keyboard.press('Escape');
          // It fades out: a click before that would open it again.
          await expect(dropdown).toBeHidden();
          await button.focus();
          await page.keyboard.press('Enter');
          await expect(dropdown).toHaveCSS('opacity', '1');
          await page.keyboard.press('End');
          await page.waitForTimeout(400);
          let keyLast = await dropdown.isVisible() && await readable(lines.last());
          // Lines that are links can be walked with Tab as well.
          for (let step = 0; !keyLast && name === 'required' && step < 150 && await dropdown.isVisible(); step += 1) {
            await page.keyboard.press('Tab');
            if (await lines.last().evaluate((line) => line === document.activeElement)) keyLast = await readable(lines.last());
          }
          const got = { fits: box.top >= 0 && box.bottom <= box.window, wheelLast, wheelFirst, keyLast };
          facts.push(`${where}: ${JSON.stringify({ ...box, ...got })}`);
          expect.soft(got, where).toEqual({ fits: true, wheelLast: true, wheelFirst: true, keyLast: true });
        }
      }
    }
    console.log(facts.join('\n'));
  });
}

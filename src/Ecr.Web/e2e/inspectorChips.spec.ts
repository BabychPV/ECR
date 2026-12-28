import { expect, test } from '@playwright/test';
import { openDocument, type DocumentWorld } from './documentWorld';

/**
 * The head of the inspector: the period and the address of the chosen cell are read whole and lie neither on each other nor on the button that
 * closes the panel; a long address goes on in the next line. Made-up data in the browser (`documentWorld.ts`), no stand is needed.
 */
test.setTimeout(300_000);

const Long = 'Average_monthly_consumption_of_the_auxiliary_equipment of the northern boiler house, thousand cubic metres';
const world = (header: string): DocumentWorld => ({
  sheet: { en: 'Fuel', ru: 'Топливо', kz: 'Отын' },
  table: { en: 'Fuel by month', ru: 'Топливо по месяцам', kz: 'Айлар бойынша отын' },
  year: true,
  columns: [{ code: 'NOTE', header, dataType: 'String' }, { code: 'M1', header: 'January', dataType: 'Decimal', scale: 1, isMonthColumn: true, monthNumber: 1 }],
  rows: Array.from({ length: 5 }, (_, i) => ({ cells: { NOTE: `Boiler ${String(i + 1)}`, M1: String(i) } })),
});

for (const language of ['en', 'ru', 'kz'] as const) {
  for (const [kind, header] of [['short', 'Boiler'], ['long', Long]] as const) {
    test(`${language}, ${kind} name of a column: the chips of the inspector stand apart`, async ({ page }, info) => {
      await page.setViewportSize({ width: 1366, height: 768 });
      const grid = await openDocument(page, world(header), language);
      await grid.locator('revogr-data[type="rgRow"] .rgCell').first().click();
      await page.locator('[data-inspector-issues]').first().click();
      const head = page.locator('aside.ecr-insp .ecr-insp-head');
      await expect(head.locator('[data-inspector-address]')).toContainText(header);
      for (const width of [1190, 1366, 1600, 1920]) {
        await page.setViewportSize({ width, height: 768 });
        await page.waitForTimeout(300);
        await head.screenshot({ path: info.outputPath(`${language}-${kind}-${String(width)}.png`) });
        const wrong = await head.evaluate((element) => {
          const parts = ['[data-inspector-period]', '[data-inspector-address]', 'button'].map((selector) => {
            const part = element.querySelector<HTMLElement>(selector);
            if (part === null) throw new Error(`no ${selector}`);
            return { selector, part, box: part.getBoundingClientRect() };
          });
          const own = element.getBoundingClientRect();
          const found: string[] = [];
          for (const [index, { selector, part, box }] of parts.entries()) {
            if (part.scrollWidth > part.clientWidth + 1 || part.scrollHeight > part.clientHeight + 1) found.push(`${selector} is cut`);
            if (box.left < own.left || box.right > own.right + 1 || box.top < own.top || box.bottom > own.bottom + 1) found.push(`${selector} is out of the head`);
            for (const other of parts.slice(index + 1)) {
              const beside = box.right <= other.box.left + 1 || other.box.right <= box.left + 1;
              const under = box.bottom <= other.box.top + 1 || other.box.bottom <= box.top + 1;
              if (!beside && !under) found.push(`${selector} lies on ${other.selector}`);
            }
          }

          return found;
        });
        expect.soft(wrong, `${language} ${kind} ${String(width)}`).toEqual([]);
      }
    });
  }
}

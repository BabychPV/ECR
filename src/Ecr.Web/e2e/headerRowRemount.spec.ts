import { expect, test, type Page } from '@playwright/test';
import { openDocument, type DocumentWorld } from './documentWorld';
import { seedTexts } from './gridWorld';

/**
 * F387: after work with the side panel "Discussion · History" stood in the row of the state, though the "Document header" row was on the
 * screen. The page is mounted anew, with everything in the cache, when its language changes. Made-up data in a real browser: no stand is needed.
 */
test.setTimeout(240_000);

const world: DocumentWorld = {
  sheet: { en: 'Stationary Equipment', ru: 'Стационарное оборудование', kz: 'Стационарлық жабдық' },
  table: { en: 'Air emissions inventory', ru: 'Выбросы в атмосферу', kz: 'Ауаға шығарындылар' },
  year: false,
  discussion: true,
  header: [{ code: 'OPERATOR', label: 'Operator', dataType: 'String', value: 'Operator one' }],
  columns: [{ code: 'VAL', header: 'Value', dataType: 'Decimal', scale: 2 }],
  rows: [{ cells: { VAL: '1' } }],
};

/**
 * ⛔ The page as people get it. The stand serves the development build, whose `StrictMode` runs the effects of a new page twice: the word that
 * the old page had erased was said again, and this fault was never seen here.
 */
async function withoutStrictMode(page: Page): Promise<() => boolean> {
  let done = false;
  await page.route(/\/src\/main\.tsx/, async (route) => {
    const response = await route.fetch();
    const body = (await response.text()).replace(/(jsxs?(?:DEV)?\()\s*StrictMode\s*,/, (_all, call: string) => {
      done = true;

      return `${call}(props) => props.children,`;
    });
    await route.fulfill({ response, body });
  });

  return () => done;
}

/** What is wrong with the place of the button: it must stand on the row of the header, at its right end. */
async function misplaced(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const tools = document.querySelector('[data-discussion-trigger]')?.getBoundingClientRect();
    const row = document.querySelector('.ecr-head-header-toggle button')?.getBoundingClientRect();
    if (tools === undefined || row === undefined) return ['the button or the row is not there'];
    const middle = tools.top + tools.height / 2;

    return [
      ...(document.querySelector('.ecr-head-header-tools [data-discussion-trigger]') === null ? ['the button is not in the place of the header row'] : []),
      ...(middle < row.top || middle > row.bottom ? [`the button is at ${String(Math.round(middle))}, the row from ${String(Math.round(row.top))} to ${String(Math.round(row.bottom))}`] : []),
    ];
  });
}

for (const width of [1366, 1900]) {
  test(`${String(width)} px: the buttons stay on the header row after the panel was used and the page was mounted anew`, async ({ page }, info) => {
    await page.setViewportSize({ width, height: 900 });
    const released = await withoutStrictMode(page);
    await openDocument(page, world, 'en');
    expect(released(), 'the page runs without StrictMode').toBe(true);
    await expect(page.locator('[data-discussion-trigger]')).toBeVisible({ timeout: 60_000 });
    expect(await misplaced(page), 'opened').toEqual([]);

    for (const panel of ['[data-inspector-issues]', '[data-discussion-trigger]']) {
      await page.locator(panel).first().click();
      await expect(page.locator('[data-inspector]')).toBeVisible();
      await page.waitForTimeout(400);
      expect.soft(await misplaced(page), `${panel} open`).toEqual([]);
    }

    // The panel stays open (`panel=` is in the address) and the language changes: the page is mounted anew.
    for (const language of ['ru', 'en'] as const) {
      await page.route(new RegExp(`/api/v1/ui-strings/${language}`), (route) =>
        route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ language, revision: 2, strings: seedTexts(language) }) }));
      await page.locator('[data-doc-headrow]').evaluate((node) => { node.setAttribute('data-before', ''); });
      await page.evaluate(async (lang) => {
        const i18n = (await import(/* @vite-ignore */ `${window.location.origin}/src/shared/i18n/index.ts`)) as { loadCatalog: (lang: string, scope: string) => Promise<void> };
        await i18n.loadCatalog(lang, 'private');
      }, language);
      await expect(page.locator('[data-doc-headrow]:not([data-before])'), 'the page is mounted anew').toBeAttached({ timeout: 30_000 });
      await expect(page.locator('[data-discussion-trigger]')).toBeVisible({ timeout: 30_000 });
      await page.waitForTimeout(700);
      await page.screenshot({ path: info.outputPath(`header-row-${String(width)}-${language}.png`) });
      expect.soft(await misplaced(page), `${language}: after the page was mounted anew`).toEqual([]);
    }

    // Another page and back: the document is mounted anew from the cache, with the panel in its address.
    await page.locator('nav a[href="/my-groups"]').click();
    await expect(page.locator('[data-doc-headrow]')).toHaveCount(0);
    await page.goBack();
    await expect(page.locator('[data-discussion-trigger]')).toBeVisible({ timeout: 30_000 });
    await page.waitForTimeout(700);
    await page.screenshot({ path: info.outputPath(`header-row-${String(width)}-back.png`) });
    expect.soft(await misplaced(page), 'back from another page').toEqual([]);
  });
}

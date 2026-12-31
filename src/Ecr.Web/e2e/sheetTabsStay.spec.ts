import { expect, test, type Page } from '@playwright/test';
import { createMultiSheetDocument, signIn, type MultiSheetDocument } from './multiSheet';

/**
 * F397 in a real browser: the tabs of the sheets are on the page before the grid is, and go into its panel when it has loaded. The file of the grid is held
 * back until the test has pressed a tab, given it the focus or scrolled the strip. jsdom knows neither a click lost by a moved element nor a width.
 *
 * Run (stand - `tools/e2e-stand.ps1`): `npx playwright test sheetTabsStay`.
 */
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const SheetCount = 8;
const Repeats = 3;

/** The grid: of the dev server and of a build. */
const GridChunk = /\/(src\/features\/grid\/SheetWorkspace\.tsx|assets\/SheetWorkspace-[\w-]+\.js)(\?.*)?$/;

let doc: MultiSheetDocument | undefined;

/** Opens the document on a sheet, without its grid; the answer lets the grid come. */
async function openWithoutGrid(page: Page, sheet: number): Promise<() => void> {
  doc ??= await createMultiSheetDocument(page, SheetCount, 5);
  let release = (): void => undefined;
  const held = new Promise<void>((resolve) => {
    release = resolve;
  });
  await page.unroute(GridChunk);
  await page.route(GridChunk, async (route) => {
    await held;
    await route.continue();
  });
  await page.goto(`/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}&sheet=S${String(sheet)}`);
  await expect(page.getByRole('tablist').getByRole('tab')).toHaveCount(SheetCount, { timeout: 60_000 });
  await expect(tab(page, sheet)).toHaveAttribute('aria-selected', 'true');
  await expect(page.locator('.ecr-sheet-panel')).toHaveCount(0);
  return release;
}

const tab = (page: Page, sheet: number) => page.getByRole('tab', { name: new RegExp(`^Sheet ${String(sheet)} `) });

/** The strip stands in the panel of the grid. */
async function expectInPanel(page: Page): Promise<void> {
  await expect(page.locator('.ecr-sheet-panel').getByRole('tablist')).toBeVisible({ timeout: 60_000 });
}

/** Where the tab and the strip begin and end. */
async function edges(page: Page, sheet: number): Promise<{ tabLeft: number; tabRight: number; left: number; right: number }> {
  return tab(page, sheet).evaluate((element) => {
    const box = element.getBoundingClientRect();
    const strip = (element.closest('[role="tablist"]') as HTMLElement).getBoundingClientRect();
    return { tabLeft: box.left, tabRight: box.right, left: strip.left, right: strip.right };
  });
}

test.describe('The tabs of the sheets when the grid appears (F397)', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: no stand, nothing to check. Stand: tools/e2e-stand.ps1.');

  test.beforeEach(async ({ page }) => {
    test.setTimeout(300_000);
    await page.setViewportSize({ width: 1280, height: 800 });
    await signIn(page);
  });

  test('a tab pressed before the grid and released after it opens its sheet', async ({ page }) => {
    for (let i = 0; i < Repeats; i += 1) {
      const release = await openWithoutGrid(page, 1);
      const box = await tab(page, 2).boundingBox();
      if (box === null) throw new Error('the tab has no box');
      await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
      await page.mouse.down();
      release();
      await expect(page.getByTestId('grid-hscroll')).toBeVisible({ timeout: 60_000 });
      // The grid above pushes the strip away from under the pointer, which has not moved.
      const now = await tab(page, 2).boundingBox();
      const slid = `the tab has slid by ${String(Math.round((now?.x ?? 0) - box.x))}, ${String(Math.round((now?.y ?? 0) - box.y))} px`;
      console.log(`run ${String(i + 1)}: ${slid}`);
      await page.mouse.up();

      await expect(tab(page, 2), `run ${String(i + 1)}: the click is lost, ${slid}`).toHaveAttribute('aria-selected', 'true');
      await expect(page).toHaveURL(/[?&]sheet=S2(&|$)/);
      await expectInPanel(page);
    }
  });

  test('a tab in focus keeps it, and the arrow goes on from it', async ({ page }) => {
    for (let i = 0; i < Repeats; i += 1) {
      const release = await openWithoutGrid(page, 1);
      await tab(page, 1).focus();
      release();
      await expectInPanel(page);

      await expect(tab(page, 1), `run ${String(i + 1)}: the focus is lost`).toBeFocused();
      await page.keyboard.press('ArrowRight');
      await expect(tab(page, 2)).toBeFocused();
    }
  });

  test('the open tab is whole beside the scroll of the grid', async ({ page }) => {
    for (let i = 0; i < Repeats; i += 1) {
      const release = await openWithoutGrid(page, 5);
      const before = await edges(page, 5);
      expect(before.tabRight, 'the open tab is in sight before the grid').toBeLessThanOrEqual(before.right + 1);
      release();
      await expectInPanel(page);

      const narrow = await edges(page, 5);
      expect(narrow.right - narrow.left, 'the strip has to become narrower, or this proves nothing').toBeLessThan(before.tabRight - before.left);
      await expect
        .poll(async () => {
          const now = await edges(page, 5);
          return now.tabLeft >= now.left - 1 && now.tabRight <= now.right + 1;
        }, { message: `run ${String(i + 1)}: the open tab is cut off` })
        .toBe(true);
    }
  });

  test('a strip that the person has scrolled stays where they left it', async ({ page }) => {
    const release = await openWithoutGrid(page, 5);
    const strip = page.getByRole('tablist');
    await strip.hover();
    await expect.poll(() => strip.evaluate((element) => element.scrollLeft)).toBeGreaterThan(0);
    await page.mouse.wheel(0, -5000);
    await expect.poll(() => strip.evaluate((element) => element.scrollLeft)).toBe(0);
    release();
    await expectInPanel(page);
    await expect(page.getByTestId('grid-hscroll')).toBeVisible();
    await page.waitForTimeout(500);

    expect(await strip.evaluate((element) => element.scrollLeft)).toBe(0);
  });
});

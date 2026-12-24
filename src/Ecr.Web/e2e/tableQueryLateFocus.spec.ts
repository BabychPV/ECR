import { expect, test, type Page } from '@playwright/test';

/**
 * fx-grid-late-focus: the REAL grid draws its cursor a frame after the click and gives the cell the browser's focus only then. A click and Ctrl+Shift+L
 * in ONE task stand for a person who is faster than the drawing (a heavy table): the focus must stay on «+ Filter», and the cursor on the cell.
 * No database stand needed (`DocumentGridGateStandPage`).
 */
const cell = (row: number): string => `revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="1"][data-rgrow="${String(row)}"]`;

/** Clicks the cell, presses the shortcut before the drawing and waits until the drawing has been reported. */
async function clickAndLeave(page: Page, row: number): Promise<void> {
  await page.evaluate(async (selector) => {
    const target = document.querySelector(selector) as HTMLElement;
    const box = target.getBoundingClientRect();
    const at = { bubbles: true, cancelable: true, composed: true, clientX: box.x + box.width / 2, clientY: box.y + box.height / 2 };
    const drawn = new Promise<void>((resolve) => document.addEventListener('afterfocus', () => resolve(), { once: true }));
    target.dispatchEvent(new MouseEvent('mousedown', at));
    target.dispatchEvent(new MouseEvent('mouseup', at));
    target.dispatchEvent(new KeyboardEvent('keydown', { key: 'L', code: 'KeyL', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true }));
    await drawn;
    await new Promise((resolve) => setTimeout(resolve, 0)); // the library's listener has run too
  }, cell(row));
}

test.describe.configure({ retries: 0 });
test('REPEAT20 forced: Ctrl+Shift+L pressed before the grid has drawn the clicked cell keeps the focus', async ({ page }) => {
  await page.goto('/_key-commit-gate/document');
  await expect(page.locator(cell(0))).toBeVisible({ timeout: 30_000 });
  await expect(page.locator('[data-tq-add]')).toBeVisible();
  await clickAndLeave(page, 2);
  await expect(page.locator('[data-tq-add]')).toBeFocused();

  // Esc goes back to the table, and the arrows go on from the clicked cell.
  await page.keyboard.press('Escape');
  await page.keyboard.press('ArrowDown');
  await expect(page.locator(cell(3))).toBeFocused();
});

test('REPEAT20 control: without the step being noted the cell takes the focus', async ({ page }) => {
  await page.addInitScript(() => window.addEventListener('applyfocus', (event) => event.stopImmediatePropagation(), true));
  await page.goto('/_key-commit-gate/document');
  await expect(page.locator(cell(0))).toBeVisible({ timeout: 30_000 });
  await expect(page.locator('[data-tq-add]')).toBeVisible();
  await clickAndLeave(page, 2);
  await expect(page.locator(cell(2))).toBeFocused();
});

import { expect, test, type Page } from '@playwright/test';
import { createMultiSheetDocument, signIn } from './multiSheet';

/**
 * ✎ fx-policy-dialog-1366 (тестер b67): «Manage policies» на 1366×768 ховало «Save»/«Close» під нижнім краєм екрана,
 * а підписи осі календаря («Jan 27», «Today, Dec 13») обрізались і наповзали одне на одне.
 * Тіло вікна скролиться, футер із кнопками закріплений; підписи місяців не перекриваються на 1366 і 1600.
 */

async function openPolicies(page: Page): Promise<void> {
  await signIn(page);
  const { documentId, periodKey } = await createMultiSheetDocument(page, 1, 1);
  const response = await page.request.get(`/api/v1/documents/${String(documentId)}?periodKey=${String(periodKey)}`);
  const card = (await response.json()) as { readonly projectId: number };
  await page.goto(`/projects/${String(card.projectId)}/general`);
  await page.getByRole('button', { name: /^Manage period policies…$/ }).click();
  await expect(page.getByRole('dialog')).toBeVisible();
  await expect(page.locator('[data-policy-editor]').first()).toBeVisible({ timeout: 60_000 });
}

for (const size of [
  { width: 1366, height: 768 },
  { width: 1600, height: 900 },
]) {
  test(`policy dialog ${String(size.width)}x${String(size.height)}: footer buttons stay in the viewport, axis labels do not collide`, async ({
    page,
  }) => {
    test.setTimeout(300_000);
    await page.setViewportSize(size);
    await openPolicies(page);

    const editor = page.locator('[data-policy-editor]').first();
    // The calendar arrives ~0.3 s after the window and makes it taller: measured before that, the footer looks fine (22.12: Save
    // passed and Close, in the same footer, failed). Wait for the calendar, then for two equal measurements in a row.
    await expect(page.locator('.ecr-polcal-axis .ecr-polcal-month-label').first()).toBeVisible({ timeout: 60_000 });
    let previous = '';
    await expect
      .poll(
        async () => {
          const now = JSON.stringify(await page.locator('.ecr-policy-modal-content').boundingBox());
          const settled = now === previous;
          previous = now;
          return settled;
        },
        { message: 'the dialog did not settle', intervals: [250] },
      )
      .toBe(true);
    // Whatever policies the stand has: the tallest the window may get still ends on the screen.
    const lowest = await page.locator('.ecr-policy-modal-content').evaluate((node) => node.getBoundingClientRect().top + Number.parseFloat(getComputedStyle(node).maxHeight));
    expect(lowest, 'top + max-height of the dialog').toBeLessThanOrEqual(size.height);
    for (const name of [/^Save$/, /^Close$/]) {
      const button = editor.getByRole('button', { name });
      await expect(button).toBeVisible();
      const box = await button.boundingBox();
      expect(box, String(name)).not.toBeNull();
      const { y, height } = box as { y: number; height: number };
      expect(y, `${String(name)} top`).toBeGreaterThanOrEqual(0);
      expect(y + height, `${String(name)} bottom within ${String(size.height)}`).toBeLessThanOrEqual(size.height);
    }

    // Підписи осі: бокси сусідніх підписів не перетинаються й не виходять за вікно.
    const boxes = await page.locator('.ecr-polcal-axis .ecr-polcal-month-label').evaluateAll((nodes) =>
      nodes.map((node) => {
        const r = node.getBoundingClientRect();
        return { left: r.left, right: r.right, top: r.top, bottom: r.bottom };
      }),
    );
    expect(boxes.length).toBeGreaterThan(3);
    for (let i = 1; i < boxes.length; i += 1) {
      const prev = boxes[i - 1] as { right: number };
      const cur = boxes[i] as { left: number };
      expect(cur.left, `month label ${String(i)} overlaps previous`).toBeGreaterThanOrEqual(prev.right - 0.5);
    }
    const last = boxes[boxes.length - 1] as { right: number };
    expect(last.right).toBeLessThanOrEqual(size.width);

    await page.screenshot({ path: `test-results/policy-dialog-${String(size.width)}.png` });
  });
}

/**
 * fx-policy-dialog-save-below-768: the list of policies stands above the editor, and the stand gathers policies from other specs. With enough of
 * them the editor began below the fold, and its pinned buttons went down with it. Here the list is long by itself, in every language.
 */
test('policy dialog: many policies do not push Save and Close out of the window - en/ru/kz', async ({ page }) => {
  test.setTimeout(300_000);
  await openPolicies(page);
  const url = page.url();
  const stamp = String(Date.now());
  for (let i = 0; i < 15; i += 1) {
    const made = await page.request.post('/api/v1/projects/period-policies', {
      data: { code: `E2EPOL${stamp}${String(i)}`, openOffsetDays: 0, graceOffsetDays: 10, hardCloseOffsetDays: 20, yearGraceOffsetDays: 20 },
    });
    expect(made.ok(), await made.text()).toBe(true);
  }
  const language = async (value: string): Promise<void> => {
    const set = await page.request.put('/api/v1/me/preferences/language', { headers: { 'Content-Type': 'application/json' }, data: JSON.stringify(value) });
    expect(set.ok(), value).toBe(true);
  };
  const wrong: string[] = [];
  try {
    for (const lang of ['en', 'ru', 'kz']) {
      await language(lang);
      for (const height of [768, 600]) {
        await page.setViewportSize({ width: 1366, height });
        await page.goto(url);
        await page.locator('[data-policy-open]').first().click();
        await expect(page.locator('.ecr-polcal-axis .ecr-polcal-month-label').first()).toBeAttached({ timeout: 60_000 });
        await page.waitForTimeout(700);
        const problems = await page.locator('.ecr-policy-modal-content').evaluate((dialog) => {
          const frame = dialog.getBoundingClientRect();
          const buttons = Array.from(dialog.querySelectorAll('.ecr-polcal-footer button'));
          const found = buttons.length < 2 ? [`${String(buttons.length)} buttons in the footer`] : [];
          for (const button of buttons) {
            const box = button.getBoundingClientRect();
            const bottom = Math.min(frame.bottom, window.innerHeight);
            if (box.bottom > bottom + 0.5 || box.top < frame.top || box.right > frame.right + 0.5) {
              found.push(`${(button.textContent ?? '').trim()}: ${box.top.toFixed(0)}-${box.bottom.toFixed(0)}, the window ends at ${bottom.toFixed(0)}`);
            }
          }
          const chosen = dialog.querySelector('[data-policy-row][data-selected]')?.getBoundingClientRect();
          const list = dialog.querySelector('[data-policy-list]')?.getBoundingClientRect();
          if (chosen === undefined) found.push('no chosen policy');
          // Scrolling stops on whole pixels, the list is 245.76 px high at 768: less than a pixel of the row's padding may be missing.
          else if (list !== undefined && (chosen.top < list.top - 1 || chosen.bottom > list.bottom + 1)) {
            found.push(`the chosen policy is out of sight in the list: ${chosen.top.toFixed(2)}-${chosen.bottom.toFixed(2)} in ${list.top.toFixed(2)}-${list.bottom.toFixed(2)}`);
          }

          return found;
        });
        wrong.push(...problems.map((problem) => `${lang} ${String(height)} ${problem}`));
        await page.screenshot({ path: `test-results/policy-dialog-many-${lang}-${String(height)}.png` });
      }
    }
  } finally {
    await language('en');
  }
  expect(wrong, wrong.join(' | ')).toEqual([]);
});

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
  // The content is certainly taller than the window here: the footer sits on the lower limit whatever policies the stand has.
  { width: 1366, height: 600 },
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

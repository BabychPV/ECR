import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { signIn } from './multiSheet';
import { arrange, createEditor, Editor, editorContext, type Arranged } from './missingInputsFixture';

/**
 * ✎ integ-fx-doc-workflow-ux AC-2/AC-5 (тестер full-1206 A-07, A-10): нечислове в числовій комірці відхиляється на клієнті
 * (правка не застосовується, PATCH не йде, є пояснення), нормальне число зберігається; знімки сторінки документа 1366/1600.
 * Запуск: workflow `e2e-stand` з `grep: docWorkflowUx`. Знімки — у `DOCWF_SHOTS` (локально), інакше не пишуться.
 * ⛔ Без стенда файл ПАДАЄ (вхід/запити до API), а не пропускається (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });

const cellAt = (page: Page, col: number, row: number) =>
  page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="${String(col)}"][data-rgrow="${String(row)}"]`);

async function shot(page: Page, name: string): Promise<void> {
  const dir = process.env['DOCWF_SHOTS'];
  if (dir === undefined || dir.length === 0) return;
  mkdirSync(dir, { recursive: true });
  for (const width of [1366, 1600]) {
    await page.setViewportSize({ width, height: 900 });
    await page.waitForTimeout(400);
    await page.screenshot({ path: path.join(dir, `${name}-${String(width)}.png`) });
  }
}

test('doc-workflow-ux: non-numeric input is rejected before PATCH with an explanation; a number is saved', async ({ page, browser }) => {
  await signIn(page);
  await page.setViewportSize({ width: 1440, height: 900 });
  const created = { roleId: 0, userId: 0 };
  try {
    const ids = await createEditor(page, browser);
    created.roleId = ids.roleId;
    created.userId = ids.userId;
    const editor = await editorContext(browser, Editor.password);
    let arranged: Arranged;
    try {
      arranged = await arrange(page, editor.request);
    } finally {
      await editor.close();
    }

    await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.periodKey)}`);
    const quantity = cellAt(page, 0, 0);
    await expect(quantity).toBeVisible({ timeout: 60_000 });
    await shot(page, 'doc-open');
    await page.setViewportSize({ width: 1440, height: 900 });

    const patches: string[] = [];
    page.on('request', (request) => {
      if (request.method() === 'PATCH' && request.url().includes('/cells')) patches.push(request.postData() ?? '');
    });
    const before = (await quantity.innerText()).trim();

    for (const bad of ['abc', '1.2.3', '=1+1', '1e400', '12345678901234567890']) {
      await quantity.click();
      await page.keyboard.type(bad);
      await page.keyboard.press('Enter');
      await expect(page.locator('revo-grid .edit-input-wrapper')).toHaveCount(0, { timeout: 5_000 });
      await expect(page.getByText(/The value was not saved/).first(), `«${bad}» без пояснення`).toBeVisible({ timeout: 5_000 });
      await expect(quantity, `«${bad}» застосовано до комірки`).toHaveText(before);
    }
    await shot(page, 'numeric-rejected');
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.waitForTimeout(1_500);
    expect(patches, 'нечислове дійшло до PATCH').toEqual([]);

    await quantity.click();
    await page.keyboard.type('7');
    await page.keyboard.press('Enter');
    await expect(quantity).toHaveText('7', { timeout: 10_000 });
    await expect.poll(() => patches.length, { timeout: 10_000 }).toBeGreaterThan(0);
  } finally {
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});

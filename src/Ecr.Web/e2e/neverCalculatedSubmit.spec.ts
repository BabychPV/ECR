import { expect, test } from '@playwright/test';
import { signIn } from './multiSheet';
import { arrange, createEditor, Editor, editorContext } from './missingInputsFixture';

/**
 * A sheet nobody has calculated for the month (`ECR-SUB-4221.neverCalculated`): the Submit button says so before the click and has the
 * recalculation beside it; when that ends, the button opens by itself and the submission goes through. Run: workflow `e2e-stand`,
 * `grep: never-calculated-submit`. Without a stand the file fails, it isn't skipped.
 */
test.describe.configure({ timeout: 300_000 });

test('never-calculated-submit: the button says why, "Recalculate first" opens it without a reload', async ({ page, browser }) => {
  await signIn(page);
  await page.setViewportSize({ width: 1366, height: 900 });
  const created = { roleId: 0, userId: 0 };
  try {
    const ids = await createEditor(page, browser);
    created.roleId = ids.roleId;
    created.userId = ids.userId;
    const editor = await editorContext(browser, Editor.password);
    let doc;
    try {
      // Every input is there: the calculation is the only thing missing for the submission.
      doc = await arrange(page, editor.request, '6');
    } finally {
      await editor.close();
    }
    const submits: number[] = [];
    page.on('response', (response) => {
      if (response.request().method() === 'POST' && /\/submit(\?|$)/.test(response.url())) submits.push(response.status());
    });
    await page.goto(`/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}`);
    const submit = page.getByTestId('document-submit');
    await expect(submit).toHaveAttribute('data-blocked-by', 'server', { timeout: 60_000 });
    const first = page.getByTestId('document-head-recalculate-first');
    await expect(first).toBeVisible();
    await submit.hover();
    await expect(page.getByRole('tooltip')).toContainText('never calculated');
    await page.screenshot({ path: 'test-results/never-calculated-submit/before-1366.png' });
    await submit.click({ force: true });
    await expect(page.getByRole('dialog')).toHaveCount(0);

    await first.click();
    await expect(submit).not.toHaveAttribute('aria-disabled', 'true', { timeout: 120_000 });
    await expect(first).toHaveCount(0);
    await page.screenshot({ path: 'test-results/never-calculated-submit/after-1366.png' });
    await submit.click();
    await page.getByRole('dialog').getByRole('button', { name: /^Submit/ }).click();
    await expect.poll(() => submits.length, { timeout: 60_000 }).toBeGreaterThan(0);
    expect(submits).not.toContain(422);
  } finally {
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});

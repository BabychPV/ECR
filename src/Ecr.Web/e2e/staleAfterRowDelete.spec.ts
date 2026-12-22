import { expect, test } from '@playwright/test';
import { signIn } from './multiSheet';
import { arrange, createEditor, Editor, editorContext, ok, recalculate, type Arranged } from './missingInputsFixture';

/**
 * fx-stale-on-row-delete: the user who has just deleted a row sees in the document header that the results are out of date -
 * within 5 s and without a reload. Before the fix the header kept «Calculated with issues» (the live copy: over 60 s): a cell
 * edit woke the calculation chip, a row change did not.
 *
 * The world is synthetic (`missingInputsFixture.ts`): a template, a document with two user-added rows, a methodology, one run.
 * Real here: the row delete, the stale predicate and the answer of `calc-status`. Replaced for the PAGE only: the calculation
 * queue is «busy» (a job stays Queued, active jobs are not listed). On an idle stand the automatic recalculation starts at once
 * and would replace «out of date» by «recalculating», so the state under test would depend on the speed of the machine.
 */
test.describe.configure({ timeout: 300_000 });

const OutOfDateWithinMs = 5_000;
/** Longer than the server cache of the staleness part (`GetDocumentCalcStatusHandler.CacheLifetime`, 4 s). */
const ChipAtRestMs = 6_000;

test('stale-after-row-delete: the header says «out of date» within 5 s after a row is deleted, without a reload', async ({ page, browser }) => {
  await signIn(page);
  await page.setViewportSize({ width: 1440, height: 900 });
  const created = { roleId: 0, userId: 0 };
  try {
    Object.assign(created, await createEditor(page, browser));
    const editor = await editorContext(browser, Editor.password);
    let arranged: Arranged;
    try {
      arranged = await arrange(page, editor.request);
    } finally {
      await editor.close();
    }
    await recalculate(page, arranged);

    const period = `periodKey=${String(arranged.periodKey)}`;
    const statusUrl = `/api/v1/documents/${String(arranged.documentId)}/calc-status?${period}`;
    await expect
      .poll(
        async () => {
          const status = await ok<{ resultsStale: boolean | null; activeJobs: unknown[] }>(await page.request.get(statusUrl), 'calc-status');
          return status.activeJobs.length === 0 && status.resultsStale === false;
        },
        { timeout: 120_000, intervals: [1_000], message: 'the arranged document did not settle as calculated' },
      )
      .toBe(true);

    await page.route('**/calc-status?*', async (route) => {
      const response = await route.fetch();
      if (!response.ok()) return route.fulfill({ response });
      return route.fulfill({ json: { ...((await response.json()) as Record<string, unknown>), activeJobs: [] } });
    });
    await page.route('**/api/v1/jobs/**', (route) => route.fulfill({ json: { state: 'Queued' } }));

    await page.goto(`/documents/${String(arranged.documentId)}?${period}`);
    const chip = page.getByTestId('calc-status');
    await expect(chip).toHaveAttribute('data-calc-status', 'upToDate', { timeout: 60_000 });
    await page.evaluate(() => {
      (window as unknown as Record<string, unknown>)['__e2eNoReload'] = true;
    });

    const cell = page.locator('revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="0"][data-rgrow="0"]').first();
    await expect(cell).toBeVisible({ timeout: 30_000 });
    await cell.click();
    const remove = page.getByRole('button', { name: 'Delete row', exact: true }).first();
    await expect(remove, 'the focused row was added by a user, so it can be deleted').toBeEnabled({ timeout: 10_000 });
    await page.waitForTimeout(ChipAtRestMs);
    await expect(chip).toHaveAttribute('data-calc-status', 'upToDate');

    await remove.click();
    const deleted = page.waitForResponse((response) => response.request().method() === 'DELETE' && response.url().includes('/rows/'));
    await page.getByTestId('confirm-verb').click();
    expect((await deleted).ok(), 'the row was not deleted').toBe(true);

    await expect(chip, 'the header does not say that the results are out of date').toHaveAttribute('data-calc-status', 'stale', {
      timeout: OutOfDateWithinMs,
    });
    expect(await page.evaluate(() => (window as unknown as Record<string, unknown>)['__e2eNoReload'])).toBe(true);
  } finally {
    await page.unrouteAll({ behavior: 'ignoreErrors' });
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});

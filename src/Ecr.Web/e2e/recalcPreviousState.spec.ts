import { expect, test } from '@playwright/test';
import { signIn } from './multiSheet';
import { arrange, createEditor, Editor, editorContext, type Arranged } from './missingInputsFixture';

/**
 * integ-recalc-atomic-visibility step 5: a recalculation replaces the results of a month in one switch. Until the shown month is
 * switched, the document says that the previous results are shown; after the switch the line is gone, although the run goes on.
 *
 * The document is synthetic (`missingInputsFixture.ts`). Replaced for the PAGE only: the answer of `calc-status` - a real run of
 * several months cannot be held at a chosen month. The page polls it by itself every second while a job is active.
 * Without a stand the file FAILS (sign-in and API calls), it does not skip (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });

const PreviousShown = 'Recalculating: the previous calculation results are shown until the new ones are ready.';

test('recalcPreviousState: the line is shown while the shown month is not switched yet, and goes away after the switch', async ({ page, browser }) => {
  await signIn(page);
  await page.setViewportSize({ width: 1366, height: 900 });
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

    const { documentId, periodKey } = arranged;
    const now = new Date().toISOString();
    const status = (activeJobs: unknown[]) => ({
      documentId, periodKey, year: null, resultsStale: false, resultsStaleSince: null, resultsStaleUndetermined: null,
      staleMonths: [], activeJobs, calculatedAt: now, lastFailure: null,
    });
    const run = (currentPeriodKey: number, stepDone: number) => status([{
      jobId: 'e2e-run', state: 'Running', kind: 'manual', percent: 50, queuePosition: null, estimatedStartAt: null,
      stepDone, stepTotal: 3, currentPeriodKey, queuedAt: now, startedAt: now, own: false, startedByDisplayName: 'E2E colleague',
    }]);
    let answer = run(periodKey, 1);
    await page.route('**/calc-status?*', (route) => route.fulfill({ json: answer }));

    await page.goto(`/documents/${String(documentId)}?periodKey=${String(periodKey)}`);
    await expect(page.locator('revo-grid').first()).toBeVisible({ timeout: 60_000 });
    const chip = page.getByTestId('calc-status');
    const line = page.getByTestId('notice-calc-previous-state');
    await expect(chip).toContainText('(1 of 3)', { timeout: 30_000 });
    await expect(line, 'the shown month is not switched yet').toContainText(PreviousShown);
    await expect(page.getByText(PreviousShown), 'the text is on the page once').toHaveCount(1);

    // The shown month is switched, the run is on the next one. December has no next month in its year: there the run ends.
    if (periodKey % 100 < 12) {
      answer = run(periodKey + 1, 2);
      await expect(chip).toContainText('(2 of 3)', { timeout: 15_000 });
      await expect(chip).toHaveAttribute('data-calc-status', 'running');
      await expect(line, 'the shown month is already switched').toHaveCount(0);
    }

    answer = status([]);
    await expect(page.locator('[data-calc-status="running"]'), 'the run has ended').toHaveCount(0, { timeout: 15_000 });
    await expect(page.getByText(PreviousShown)).toHaveCount(0);
  } finally {
    await page.unrouteAll({ behavior: 'ignoreErrors' });
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});

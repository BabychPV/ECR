import { expect, test, type Page } from '@playwright/test';
import { signIn } from './multiSheet';
import { arrange, createEditor, Editor, editorContext, type Arranged } from './missingInputsFixture';

/**
 * integ-recalc-atomic-visibility step 5: a recalculation replaces the results of a month in one switch. The calculation chip says that the
 * previous results are shown until the rows on the screen are read again: the words stay when the run goes on to the next month, and go
 * after the run has ended and the page has read the table (its own re-read, nothing is pressed).
 * The rule of `gridToolbarStatuses.spec.ts` holds: the grid top stays within 1 px before the run, with the words, after the switch and
 * after the end - en/ru/kz x 1366/1600 px. The words are readable without a click: the chip is not cut.
 *
 * The document is synthetic (`missingInputsFixture.ts`). Replaced for the PAGE only: the answer of `calc-status` - a real run of
 * several months cannot be held at a chosen month. The page polls it by itself every second while a job is active.
 * Without a stand the file FAILS (sign-in and API calls), it does not skip (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });

const Texts = {
  en: { words: 'previous results shown', sentence: 'Recalculating: the previous calculation results are shown until the new ones are ready.' },
  ru: { words: 'прежние результаты', sentence: 'Идёт пересчёт: показаны прежние результаты расчёта, пока не готовы новые.' },
  kz: { words: 'бұрынғы нәтижелер', sentence: 'Қайта есептеу жүріп жатыр: жаңалары дайын болғанша бұрынғы есептеу нәтижелері көрсетілген.' },
} as const;
const Languages = ['en', 'ru', 'kz'] as const;
const Widths = [1366, 1600] as const;

/** The language is a preference of the signed-in user, kept on the server; `en` is put back in `finally`. */
async function setLanguage(page: Page, language: string): Promise<void> {
  const answer = await page.request.put('/api/v1/me/preferences/language', { headers: { 'Content-Type': 'application/json' }, data: JSON.stringify(language) });
  expect(answer.ok(), `language ${language}: ${String(answer.status())}`).toBe(true);
}

/** Grid top once it is at rest: the same in five frames 100 ms apart (after a load or a change of the window width). */
async function gridTop(page: Page): Promise<number> {
  const seen: number[] = [];
  await expect
    .poll(
      async () => {
        seen.push(Math.round(((await page.locator('revo-grid').first().boundingBox())?.y ?? -1) * 10) / 10);
        const last = seen.slice(-5);
        return last.length === 5 && last[0] !== -1 && last.every((top) => top === last[0]);
      },
      { timeout: 15_000, intervals: [100], message: 'the grid does not come to rest' },
    )
    .toBe(true);
  return seen.at(-1) ?? -1;
}

test('recalcPreviousState: the chip says «previous results shown» until the table is read again, and the grid stays in place — en/ru/kz × 1366/1600', async ({ page, browser }) => {
  await signIn(page);
  await page.setViewportSize({ width: 1366, height: 900 });
  const created = { roleId: 0, userId: 0 };
  const lines: string[] = [];
  const moved: string[] = [];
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
      stepDone, stepTotal: 12, currentPeriodKey, queuedAt: now, startedAt: now, own: false, startedByDisplayName: 'E2E colleague',
    }]);
    let answer = status([]);
    await page.route('**/calc-status?*', (route) => route.fulfill({ json: answer }));
    const chip = page.getByTestId('calc-status');
    const words = page.getByTestId('calc-previous-results');
    // Not «no chip»: with calculation problems an up-to-date document keeps one.
    const running = page.locator('[data-calc-status="running"]');

    for (const language of Languages) {
      await setLanguage(page, language);
      const calm = new Map<number, number>();
      const measure = async (what: string): Promise<void> => {
        for (const width of Widths) {
          await page.setViewportSize({ width, height: 900 });
          const top = await gridTop(page);
          if (!calm.has(width)) calm.set(width, top);
          const line = `${language} ${String(width)} ${what}: ${String(calm.get(width))} -> ${String(top)}`;
          lines.push(line);
          if (Math.abs(top - (calm.get(width) ?? Number.NaN)) > 1) moved.push(line);
          if (what === 'previous results' || what === 'after the switch') {
            const cut = await words.evaluate((element) => {
              const limit = Math.min(...['[data-testid="calc-status-chip"]', '.ecr-doc-status'].map((part) => element.closest(part)?.getBoundingClientRect().right ?? 0));
              return Math.round(element.getBoundingClientRect().right - limit);
            });
            expect(cut, `${language} ${String(width)}: the words are cut by this many px`).toBeLessThanOrEqual(0);
          }
        }
      };
      const open = async (): Promise<void> => {
        await page.goto(`/documents/${String(documentId)}?periodKey=${String(periodKey)}`);
        await expect(page.locator('revo-grid revogr-data[type="rgRow"] .rgCell').first()).toBeVisible({ timeout: 60_000 });
        await expect(page.locator('html')).toHaveAttribute('lang', language === 'kz' ? /^(kz|kk)$/ : language);
      };

      answer = status([]);
      await open();
      await expect(running, 'no run yet').toHaveCount(0);
      await measure('before the run');

      // At rest the page does not poll, so it learns about the run from the next load.
      answer = run(periodKey, 10);
      await open();
      await expect(words, 'the shown month is not switched yet').toContainText(Texts[language].words, { timeout: 30_000 });
      await measure('previous results');
      await page.getByTestId('calc-status-chip').click();
      await expect(page.getByRole('dialog').getByText(Texts[language].sentence)).toBeVisible();
      await page.keyboard.press('Escape');

      // The shown month is switched, the run is on the next one, the table still has the old rows. December has no next month in its year:
      // there the run just ends.
      if (periodKey % 100 < 12) {
        answer = run(periodKey + 1, 11);
        // The second answer: the page has surely worked through the first one.
        for (let seen = 0; seen < 2; seen += 1) await page.waitForResponse(/calc-status\?/, { timeout: 15_000 });
        await expect(words, 'the rows on the screen are still the old ones').toContainText(Texts[language].words);
        await expect(chip).toHaveAttribute('data-calc-status', 'running');
        await measure('after the switch');
      }

      const reread = page.waitForResponse(/\/tables\/\d+(\/|\?|$)/, { timeout: 30_000 });
      answer = status([]);
      await expect(running, 'the run has ended').toHaveCount(0, { timeout: 15_000 });
      expect((await reread).ok(), 'the page reads the table again by itself').toBe(true);
      await expect(words, 'the new rows are on the screen').toHaveCount(0, { timeout: 15_000 });
      await measure('after the end');
    }
    console.log(`recalcPreviousState: ${lines.join(' | ')}`);
    expect(moved, `the grid moved: ${moved.join(' | ')}`).toEqual([]);
  } finally {
    await page.unrouteAll({ behavior: 'ignoreErrors' });
    await setLanguage(page, 'en');
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});

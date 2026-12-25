import { expect, test } from '@playwright/test';
import { openDocument, type DocumentWorld } from './documentWorld';

/**
 * A document of a month that waits for a decision: «Approve» and «Return» name the month and are 90 px wider each. With a panel open they went to a
 * row of their own and the table 38 px down. Now the head drops the month from the buttons when there is no room (it stands beside the name of the
 * sheet) and keeps the whole label in the hint. Made-up data in a real browser (`documentWorld.ts`): no stand is needed.
 */
test.setTimeout(240_000);

const month: DocumentWorld = {
  sheet: { en: 'Stationary Equipment', ru: 'Стационарное оборудование', kz: 'Стационарлық жабдық' },
  table: { en: 'Air emissions inventory', ru: 'Выбросы в атмосферу', kz: 'Ауаға шығарындылар' },
  year: false,
  submittedBy: 'Person',
  discussion: true,
  columns: [{ code: 'NAME', header: 'Name', dataType: 'String' }, { code: 'VAL', header: 'Value', dataType: 'Decimal', scale: 2 }],
  rows: Array.from({ length: 5 }, (_, i) => ({ cells: { NAME: `Row ${String(i + 1)}`, VAL: String(i) } })),
};
const labels = {
  en: { full: ['Approve: January 2026', 'Return for edits: January 2026'], short: ['Approve', 'Return for edits'] },
  ru: { full: ['Утвердить: Январь 2026', 'Вернуть в работу: Январь 2026'], short: ['Утвердить', 'Вернуть в работу'] },
  kz: { full: ['Бекіту: Қаңтар 2026', 'Жұмысқа қайтару: Қаңтар 2026'], short: ['Бекіту', 'Жұмысқа қайтару'] },
} as const;

for (const language of ['en', 'ru', 'kz'] as const) {
  test(`${language}: the actions stay in the row of the state and the table where it was, whatever panel is open`, async ({ page }, info) => {
    await page.setViewportSize({ width: 1600, height: 900 });
    await openDocument(page, month, language);
    const actions = [page.getByTestId('document-approve'), page.getByTestId('document-reject')];
    const top = async (selector: string): Promise<number> => Math.round((await page.locator(selector).first().boundingBox())?.y ?? Number.NaN);
    await expect(page.getByTestId('document-approve')).toHaveText(labels[language].full[0]);
    const home = await top('revo-grid');
    for (const panel of ['none', 'issues', 'discussion'] as const) {
      if (panel === 'issues') await page.locator('[data-inspector-issues]').first().click();
      if (panel === 'discussion') await page.locator('[data-discussion-trigger]').first().click();
      for (const width of [1600, 1366]) {
        await page.setViewportSize({ width, height: 900 });
        await page.waitForTimeout(700);
        const name = `${language}-${panel}-${String(width)}`;
        await page.screenshot({ path: info.outputPath(`${name}.png`) });
        expect.soft(await top('revo-grid'), `${name}: the top of the table`).toBe(home);
        const issues = await page.locator('[data-inspector-issues]').first().boundingBox();
        for (const [i, action] of actions.entries()) {
          const box = await action.boundingBox();
          expect.soft(Math.abs((box?.y ?? 0) + (box?.height ?? 0) / 2 - (issues?.y ?? 0) - (issues?.height ?? 0) / 2), `${name}: one row`).toBeLessThanOrEqual(6);
          // Shorter or not, the hint and the screen reader have the month.
          await expect.soft(action, name).toHaveAccessibleName(labels[language].full[i] ?? '');
          await expect.soft(action.locator('[data-short]'), name).toHaveAttribute('title', labels[language].full[i] ?? '');
          await expect.soft(action.locator('[data-short]'), name).toHaveAttribute('data-short', labels[language].short[i] ?? '');
        }
        await expect.soft(page.getByTestId('document-head-month'), `${name}: the month beside the sheet`).toBeVisible();
        if (width === 1366 && panel === 'discussion') await expect.soft(page.locator('.ecr-doc-left'), name).toHaveAttribute('data-actions', 'short');
      }
    }
    // The room is back: so is the month.
    await page.locator('[data-discussion-trigger]').first().click();
    await page.setViewportSize({ width: 1600, height: 900 });
    await expect(page.locator('.ecr-doc-left')).not.toHaveAttribute('data-actions', 'short');
  });
}

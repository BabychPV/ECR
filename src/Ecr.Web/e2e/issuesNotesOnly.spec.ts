import { expect, test } from '@playwright/test';
import { openDocument, type DocumentWorld } from './documentWorld';

/**
 * D-616: with nothing but lines for information the Issues button has a sign and no number, in the wide head and in the narrow one, where only the
 * sign stays of it. The narrow one took the "0" from the style sheet. Made-up data in a real browser (`documentWorld.ts`): no stand is needed.
 */
test.setTimeout(240_000);

const world = (submittedBy?: string): DocumentWorld => ({
  sheet: { en: 'Stationary Equipment', ru: 'Стационарное оборудование', kz: 'Стационарлық жабдық' },
  table: { en: 'Air emissions inventory', ru: 'Выбросы в атмосферу', kz: 'Ауаға шығарындылар' },
  year: false,
  ...(submittedBy === undefined ? {} : { submittedBy }),
  discussion: true,
  columns: [{ code: 'NAME', header: 'Name', dataType: 'String' }, { code: 'VAL', header: 'Value', dataType: 'Decimal', scale: 2 }],
  rows: Array.from({ length: 5 }, (_, i) => ({ cells: { NAME: `Row ${String(i + 1)}`, VAL: String(i) } })),
});
const finding = { severity: 'Warning', ruleCode: 'HRS', message: 'Hours exceed the period', tableDefId: 1, rowKey: 'R1', columnCode: 'VAL', blocksSave: false };

for (const head of ['wide', 'narrow'] as const) {
  test(`${head} head: a sign without a number, and the number with a counted issue`, async ({ page }, info) => {
    await page.setViewportSize({ width: head === 'wide' ? 2200 : 1366, height: 768 });
    let messages: unknown[] = [];
    await openDocument(page, world(head === 'wide' ? undefined : 'Person'), 'en');
    await page.route(/\/calc-status/, (route) =>
      route.fulfill({
        json: { periodKey: 202601, resultsStale: false, resultsStaleSince: null, calculatedAt: '2026-02-01T00:00:00Z', activeJobs: [], staleMonths: [{ periodKey: 202601, since: '2026-02-02T00:00:00Z', recalculable: false, lockedReason: 'approved' }] },
      }),
    );
    await page.route(/\/validation(\?|$)/, (route) => route.fulfill({ json: { documentId: 1, periodKey: 202601, runAt: '2026-02-03T08:00:00Z', validated: true, messages } }));
    for (const counted of [false, true]) {
      messages = counted ? [finding] : [];
      await page.reload();
      const issues = page.locator('[data-inspector-issues]').first();
      await expect(issues).toHaveAttribute('data-inspector-issues', counted ? '1' : '0', { timeout: 100_000 });
      await expect(issues).toHaveAccessibleName(counted ? '1 issue' : 'Issues: notes only');
      await page.waitForTimeout(700);
      const [after, label] = await issues.evaluate((button) => [
        getComputedStyle(button, '::after').content,
        getComputedStyle(button.querySelector('.mantine-Button-label')!).fontSize,
      ]);
      expect(label === '0px', 'the narrow head keeps the sign only').toBe(head === 'narrow');
      expect(after.includes('0'), after).toBe(false);
      if (head === 'narrow' && counted) expect(after).toContain('1');
      await page.screenshot({ path: info.outputPath(`${head}-${counted ? 'counted' : 'notes'}.png`) });
    }
  });
}

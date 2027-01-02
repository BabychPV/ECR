import { expect, test } from '@playwright/test';
import { seedTexts, serveWorld } from './gridWorld';

/**
 * F448: a source of a data set that starts from a table of a permit, in a real browser with made-up answers: the dialog and the list of
 * sources fit a screen of 1366, also in the language with the longest texts.
 */
const permissions = ['Registry.View', 'ReportDataset.View', 'ReportDataset.Edit', 'Template.View'];
const spec = {
  schema: 1, code: 'Limits', name: { en: 'Limits' }, description: null, consumer: null,
  columns: [{ code: 'VOLUME', kind: 'Number' }], sources: [],
};
const named = (text: string): { values: Record<string, string> } => ({ values: { en: text, ru: text, kz: text } });
const columns = [{ name: 'VOLUME', kind: 'Number', sqlType: 'decimal', isService: false, isCompanion: false }];

for (const language of ['en', 'ru', 'kz'] as const) {
  test(`a source starts from a table of a permit (${language})`, async ({ page }, info) => {
    await page.setViewportSize({ width: 1366, height: 768 });
    await serveWorld(page, { columns: [], rows: [] }, language, (at) => {
      if (at === '/me') return { userId: 1, userName: 'stand', language, permissions, denies: [], grants: {}, mustChangePassword: false, isSimulation: false, simulatedForUserId: null };
      if (at === '/report-datasets/7/draft') return { datasetId: 7, isDraft: true, publishedRevision: null, publishedSpec: null, revision: 1, rowVersion: 'AAAAAAAAB9E=', spec, viewName: 'ds_Limits' };
      if (at === '/report-datasets/7/range-check') return { checkedAt: null, items: [] };
      if (at === '/report-datasets/join-columns') return { viewName: 'pt_TYPE_A_LIMITS', exists: true, columns };
      if (at === '/registries') return Array.from({ length: 40 }, (_, i) => ({ id: i + 1, code: `LIST_${String(i)}`, nameL10n: named(`List ${String(i)} with a name that is rather long`) }));
      if (at.startsWith('/permit-types')) return { items: [{ id: 1, code: 'TYPE_A', nameL10n: named('Type A'), tables: [{ code: 'LIMITS', nameL10n: named('Limits') }] }], total: 1, nextCursor: null };
      if (at === '/report-datasets/calc-subjects') return [];
      if (at === '/templates') return { items: [], total: 0 };

      return undefined;
    });
    const texts = seedTexts(language);
    const text = (key: string): string => texts[key] ?? key;
    await page.goto('/admin/report-datasets/7');

    await page.getByRole('button', { name: text('reportDatasets.sources.add') }).click();
    const dialog = page.getByRole('dialog');
    const choose = async (field: string, option: string): Promise<void> => {
      await dialog.getByRole('textbox', { name: text(field), exact: true }).click();
      await page.getByRole('option', { name: text(option), exact: true }).click();
    };
    // The catalogue on the left: found by the name, chosen with one click, and the heading says what one row is.
    const catalogue = dialog.locator('[data-dataset-catalogue]');
    await expect(catalogue.getByRole('button', { name: 'List 39' })).toBeAttached();
    await page.screenshot({ path: info.outputPath(`catalogue-${language}.png`) });
    await catalogue.getByRole('textbox').fill('limits');
    await catalogue.getByRole('button', { name: 'Limits', exact: true }).click();
    await expect(dialog.locator('[data-dataset-row]')).toContainText(text('rds.catalogue.more.permitTable'));
    await expect(dialog.getByRole('textbox', { name: text('reportDatasets.joins.permitType') })).toHaveValue('TYPE_A');
    await expect(dialog.getByRole('textbox', { name: text('reportDatasets.joins.table') })).toHaveValue('LIMITS');
    await choose('reportDatasets.base.drafts', 'reportDatasets.base.leaveOut');
    await choose('reportDatasets.base.notInForce', 'reportDatasets.base.leaveOut');
    await choose('reportDatasets.base.day', 'reportDatasets.base.inRange');
    await expect(dialog.getByRole('textbox', { name: text('reportDatasets.base.from') })).toBeVisible();
    await expect(dialog.getByRole('textbox', { name: text('reportDatasets.base.to') })).toBeVisible();
    await expect(dialog.getByText(text('reportDatasets.pick.shapeHint'))).toHaveCount(0);
    await page.screenshot({ path: info.outputPath(`range-${language}.png`) });
    await choose('reportDatasets.base.day', 'reportDatasets.base.today');
    await dialog.getByRole('button', { name: text('reportDatasets.sources.add') }).click();

    await expect(dialog).toBeHidden();
    const list = page.locator('[data-dataset-sources]');
    await expect(list).toContainText('TYPE_A / LIMITS');
    await expect(list.getByText(text('reportDatasets.base.noMonths'))).toBeVisible();
    expect(await list.evaluate((table) => table.scrollWidth - (table.parentElement?.clientWidth ?? 0))).toBeLessThanOrEqual(1);
    await page.screenshot({ path: info.outputPath(`list-${language}.png`) });
  });
}

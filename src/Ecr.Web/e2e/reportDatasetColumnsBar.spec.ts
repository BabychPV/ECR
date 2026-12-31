import { expect, test, type Page } from '@playwright/test';
import { serveWorld } from './gridWorld';

/**
 * F392: the bar "Tick columns to remove..." of the report dataset editor lay on the last rows and on the row that adds a column. Made-up datasets
 * in the real page: no stand is needed.
 */
async function openDataset(page: Page, columns: number): Promise<void> {
  const codes = Array.from({ length: columns }, (_, i) => `Column${String(i + 1).padStart(2, '0')}`);
  const spec = {
    schema: 1, code: 'MadeUp', name: { en: 'Made up' }, consumer: null,
    columns: codes.map((code) => ({ code, kind: 'Number' })),
    sources: [{ templateCode: 'PLANT', templateVersions: null, sheetCode: 'S1', tableCode: 'T1', shape: 'Wide', label: null, fromYearMonth: null, toYearMonth: null, succeeds: null, rowFilter: null, map: Object.fromEntries(codes.map((code) => [code, { kind: 'Column', column: code }])) }],
  };
  await serveWorld(page, { columns: [], rows: [] }, 'en', (at) => {
    if (at === '/me') return { userId: 1, userName: 'stand', displayName: 'Stand User', language: 'en', permissions: ['ReportDataset.View', 'ReportDataset.Edit', 'ReportDataset.Publish'], denies: [], grants: {}, mustChangePassword: false, isSimulation: false, simulatedForUserId: null };
    if (at === '/report-datasets/1/draft') return { datasetId: 1, isDraft: true, publishedRevision: 1, publishedSpec: spec, revision: 2, rowVersion: 'AAAAAAAAB9E=', spec, viewName: 'ds_MadeUp' };
    if (at === '/report-datasets/source-columns') return { viewName: 'tbl_PLANT_S1_T1', exists: true, columns: codes.map((name) => ({ name, kind: 'Number', typeName: 'decimal', isService: false, isCompanion: false })) };
    if (at === '/report-datasets/1/range-check') {
      return { checkedAt: '2026-10-05T01:00:00Z', truncated: false, rows: [202601, 202602, 202603].map((periodKey) => ({ sourceOrdinal: 1, viewName: 'tbl_PLANT_S1_T1', periodKey, periodKinds: ['Monthly'], rows: 3 })) };
    }

    return undefined;
  });
  await page.goto('/admin/report-datasets/1');
  await expect(page.locator('[data-dataset-matrix] tbody tr')).toHaveCount(columns, { timeout: 60_000 });
  await expect(page.locator('[data-matrix-bulk]')).toBeVisible();
}

/** Rows of the table that the bar lies on, by what is on top at their middle. */
async function rowsUnderBar(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const bar = document.querySelector('[data-matrix-bulk]')?.getBoundingClientRect();
    if (bar === undefined) return ['no bar'];
    const box = document.querySelector('[data-dataset-matrix]')?.closest('[data-matrix-scroll], .mantine-Table-scrollContainer')?.getBoundingClientRect();

    return [...document.querySelectorAll('[data-dataset-matrix] tr')].flatMap((row) => {
      const at = row.getBoundingClientRect();
      const [top, bottom] = [Math.max(at.top, box?.top ?? at.top), Math.min(at.bottom, box?.bottom ?? at.bottom)];

      return bottom - top > 2 && Math.min(bottom, bar.bottom) - Math.max(top, bar.top) > 1 ? [(row.textContent ?? '').slice(0, 40) || row.querySelector('input')?.value || 'a row'] : [];
    });
  });
}

for (const columns of [5, 60]) {
  test(`reportDatasetColumnsBar: ${String(columns)} columns: the bar covers no row wherever the page is scrolled`, async ({ page }, info) => {
    for (const [width, height] of [[1366, 700], [1900, 950]] as const) {
      await page.setViewportSize({ width, height });
      await openDataset(page, columns);
      const steps = await page.evaluate(() => Math.ceil((document.documentElement.scrollHeight - window.innerHeight) / 60));
      const covered = new Set<string>();
      for (let step = 0; step <= steps; step += 1) {
        await page.evaluate((y) => window.scrollTo(0, y), step * 60);
        for (const row of await rowsUnderBar(page)) covered.add(row);
      }
      const add = page.locator('[data-dataset-matrix] tfoot tr').last();
      await add.scrollIntoViewIfNeeded();
      await page.screenshot({ path: info.outputPath(`columns-${String(columns)}-${String(width)}.png`) });
      for (const row of await rowsUnderBar(page)) covered.add(row);
      expect.soft([...covered], `${String(width)} px`).toEqual([]);
      await expect.soft(add.locator('input').first(), `${String(width)} px: the row that adds a column`).toBeInViewport();
    }
  });
}

test('reportDatasetColumnsBar: the row that adds a column stands under the headings', async ({ page }, info) => {
  await page.setViewportSize({ width: 1366, height: 700 });
  await openDataset(page, 5);
  const add = page.locator('[data-dataset-matrix] tfoot tr');
  await add.scrollIntoViewIfNeeded();
  await page.screenshot({ path: info.outputPath('add-row-1366.png') });
  const place = (selector: string, nth: number): Promise<{ left: number; right: number }> => page.locator(selector).nth(nth).evaluate((node) => {
    const { left, right } = (node.closest('th, td') ?? node).getBoundingClientRect();

    return { left: Math.round(left), right: Math.round(right) };
  });
  const heading = '[data-dataset-matrix] thead th';
  expect.soft(await place('[data-dataset-matrix] tfoot input', 0), 'the name under "Dataset column"').toEqual(await place(heading, 1));
  expect.soft(await place('[data-dataset-matrix] tfoot input:visible', 1), 'the type under "Type"').toEqual(await place(heading, 2));
  expect.soft(await add.evaluate((row) => getComputedStyle(row).borderTopWidth), 'a line above the row').toBe('1px');
  expect.soft((await place('[data-dataset-matrix] tfoot button:visible', 0)).right, 'the row ends with the table').toBe((await place(heading, 4)).right);
});

test('reportDatasetColumnsBar: one source is named once, each period in one row with its number', async ({ page }, info) => {
  await openDataset(page, 5);
  const block = page.locator('[data-dataset-range-check]');
  await block.scrollIntoViewIfNeeded();
  await page.screenshot({ path: info.outputPath('rows-not-in-dataset.png') });
  await expect(block.locator('tbody th')).toHaveCount(1);
  await expect(block.locator('tbody tr').first()).toContainText(/January 2026\s*3/);
  await expect(block.locator('tbody tr').last()).toContainText(/March 2026\s*3/);
});

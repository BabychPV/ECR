import { expect, test, type Page } from '@playwright/test';

/**
 * A list cell on a slow network: the list of the editor is a part of its own (`src/features/grid/listEditorField.ts`), and a person may open a
 * cell before it has come. What is typed is kept and becomes the search; Enter pressed too early chooses nothing and loses nothing.
 *
 * No database: the DEV route shows the real `DocumentGrid`, its server is replaced by `addInitScript` (as in `gridTooltip.spec.ts`).
 */
function installStand(): void {
  const w = window as unknown as { __standFetchInstalled?: boolean; __sent: unknown[] };
  w.__standFetchInstalled = true;
  w.__sent = [];
  const slice = {
    cellConfirmations: {}, cellPermissions: {}, cellStyles: {}, headerGroups: [], periodKey: 202_609, tableInstanceId: 9_001,
    columns: [{
      code: 'UNIT', dataType: 'Unit', defaultValue: null, displayFormat: null, header: 'Unit', headerGroupId: null, id: 1, isReadOnly: false, isRequired: false,
      isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: 0, unitId: null, unitSymbol: null, widthPx: 160,
    }],
    rows: [1, 2, 3].map((n) => ({ cells: { UNIT: 21 }, isOrphaned: false, label: null, ordinal: n, rowKey: `R${String(n)}`, rowVersion: 'v', rowKind: 'Item' })),
  };
  const units = [['kg', 21], ['t', 22], ['m3', 31]].map(([code, id]) => ({ id, code, dimensionCode: 'D', dimensionId: 1, factorToBase: '1', offsetToBase: '0', isBase: true }));
  const me = { userId: 9_001, userName: 'stand', language: 'en', permissions: ['Registry.View'], denies: [], grants: {}, mustChangePassword: false, isSimulation: false, simulatedForUserId: null };
  const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
  const original = window.fetch.bind(window);
  window.fetch = async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
    const path = new URL(typeof input === 'string' ? input : input instanceof URL ? input.href : input.url, window.location.origin).pathname;
    if (/\/documents\/9001\/tables\/9001(\/compact)?$/.test(path)) return json(slice);
    if (/\/documents\/9001\/cells$/.test(path) && init?.method === 'PATCH') {
      w.__sent.push(JSON.parse(String(init.body)));
      return json({ appliedCells: 1, rowVersions: {}, validation: [] });
    }
    if (/\/units$/.test(path)) return json(units);
    if (/\/(registries|me\/preferences)$/.test(path)) return json([]);
    if (/\/api\/v1\/me$/.test(path)) return json(me);
    return original(input, init);
  };
}

const field = (page: Page) => page.locator('.ecr-list-editor input');
const sent = (page: Page): Promise<string> => page.evaluate(() => JSON.stringify((window as unknown as { __sent: unknown[] }).__sent));

// The first visit after a start waits for the DEV server to compile the grid.
test.setTimeout(90_000);

test('a list cell opened before its list has come keeps the typing and searches by it', async ({ page }) => {
  let release: () => void = () => undefined;
  const held = new Promise<void>((resolve) => {
    release = resolve;
  });
  let asked = 0;
  await page.route(/listEditorField/, async (route) => {
    asked += 1;
    await held;
    await route.continue();
  });
  await page.addInitScript(installStand);
  // The held part would hold back the page's own load event as well.
  await page.goto('/_key-commit-gate/document', { waitUntil: 'commit' });
  const cell = page.locator('revo-grid revogr-viewport-scroll.rgCol .rgCell').filter({ hasText: 'kg' }).first();
  await expect(cell).toBeVisible({ timeout: 30_000 });

  await cell.click();
  await page.keyboard.type('m3', { delay: 60 });
  await expect(field(page)).toBeFocused();
  await expect(field(page)).toHaveValue('m3');
  await page.keyboard.press('Enter');
  await page.waitForTimeout(500);
  expect(asked).toBeGreaterThan(0);
  expect(await sent(page)).toBe('[]');
  await expect(field(page)).toHaveValue('m3');

  release();
  await expect(page.locator('.ecr-list-editor-option')).toHaveCount(1);
  await expect(field(page)).toBeFocused();
  await expect(field(page)).toHaveValue('m3');
  await page.keyboard.press('Enter');
  await expect(page.locator('.ecr-list-editor-list')).toHaveCount(0);
  await expect.poll(() => sent(page)).toContain('31');
});

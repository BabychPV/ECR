import { expect, test, type Page } from '@playwright/test';

/**
 * DESIGN-doc-server-paging PR 2 (client paging) in the REAL `DocumentGrid` and the real RevoGrid: a synthetic 5 000-row table
 * opens with ONE request (frame + first rows), the grid is full-length from the start (grey placeholders where rows are not
 * loaded), a jump to the end reads only the pages in view (`rows?from&count&rowset`), the placeholders fill, and an edit of a row
 * far down is saved with that row's version. Never `GET …/tables/{id}` (the whole slice).
 *
 * ⚠ No DB stand needed (as `gridFrozenColumns.spec.ts`): the DEV page `/_key-commit-gate/document` shows the real grid; this
 * spec's own server lives in the browser (`addInitScript` sets `__standFetchInstalled` BEFORE the app, so the page keeps its
 * hands off `fetch`). Run without a stand: `ECR_E2E_OPTIONAL=1 npx playwright test e2e/gridPagingLive.spec.ts`.
 */
const DocStand = '/_key-commit-gate/document';
const Rows = 5_000;
const PageRows = 200;
/** A page read takes this long (the design budget for a placeholder fill is ≤ 200 ms p95). */
const PageLatencyMs = 120;

interface PagingProbe {
  __patches: { rowKey: string; baseVersion: string | null; cells: { columnCode: string; value: unknown }[] }[];
  __reads: string[];
  /** `POST …/query` answers 503 while set. */
  __queryFails?: boolean;
}

/** Runs IN THE BROWSER before the app: the paging server of a synthetic table (compact form, as the API sends it). */
function installPagingStand(config: { documentId: number; tableInstanceId: number; rows: number; pageRows: number; latencyMs: number }): void {
  const w = window as unknown as PagingProbe & { __standFetchInstalled?: boolean };
  w.__standFetchInstalled = true;
  w.__patches = [];
  w.__reads = [];

  const token = 'e2e-rowset-1';
  const stored = new Map<string, string>();
  const versions = new Map<string, number>();
  const column = (code: string, ordinal: number, dataType: string, isReadOnly: boolean) => ({
    code, dataType, defaultValue: null, displayFormat: null, header: code, id: ordinal + 1, isReadOnly,
    isRequired: false, isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal, unitId: null, unitSymbol: null,
  });
  const cellColumns = ['CODE', 'QTY'];
  const row = (index: number) => {
    const rowKey = `R${String(index + 1)}`;
    return {
      k: rowKey,
      v: `v${String(versions.get(rowKey) ?? 0)}`,
      c: [0, `C${String(index + 1)}`, 1, stored.get(rowKey) ?? String(index + 1)],
      o: index + 1,
      t: 'Dynamic',
    };
  };
  const meta = {
    cellConfirmations: {},
    cellPermissions: {},
    cellStyles: {},
    periodKey: 202_609,
    tableInstanceId: config.tableInstanceId,
    columns: [column('CODE', 0, 'String', true), column('QTY', 1, 'Decimal', false)],
    rows: [],
  };
  const range = (from: number, count: number) =>
    Array.from({ length: Math.max(0, Math.min(config.rows, from + count) - from) }, (_, i) => row(from + i));
  const json = (body: unknown, status = 200): Response =>
    new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
  const base = `/api/v1/documents/${String(config.documentId)}/tables/${String(config.tableInstanceId)}`;

  const original = window.fetch.bind(window);
  window.fetch = async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
    const href = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url;
    const url = new URL(href, window.location.origin);
    const method = init?.method ?? 'GET';

    if (url.pathname.startsWith(base)) w.__reads.push(`${method} ${url.pathname}${url.search}`);

    if (url.pathname === `${base}/compact` && url.searchParams.has('rows')) {
      const rows = Number(url.searchParams.get('rows'));
      const paging = { cellBudget: config.pageRows * 2, minRows: 1, maxRows: 2000, pageRows: config.pageRows };
      return json({ slice: meta, cellColumns, rows: range(0, rows), totalRows: config.rows, rowsetToken: token, paging });
    }
    if (url.pathname === `${base}/rows` && method === 'GET') {
      const from = Number(url.searchParams.get('from'));
      const count = Number(url.searchParams.get('count'));
      await new Promise((resolve) => setTimeout(resolve, config.latencyMs));
      const page = { slice: { ...meta, columns: [] }, cellColumns, rows: range(from, count) };
      return json({ from, page, totalRows: config.rows, rowsetToken: token, rowsetChanged: url.searchParams.get('rowset') !== token });
    }
    if (url.pathname === `${base}/rows/by-keys` && method === 'POST') {
      const keys = (JSON.parse(String(init?.body)) as { rowKeys: string[] }).rowKeys;
      const rows = keys.map((key) => Number(key.slice(1)) - 1).filter((i) => i >= 0 && i < config.rows).map(row);
      return json({ from: null, page: { slice: { ...meta, columns: [] }, cellColumns, rows }, totalRows: config.rows, rowsetToken: token, rowsetChanged: false });
    }
    if (url.pathname === `${base}/query` && method === 'POST') {
      await new Promise((resolve) => setTimeout(resolve, config.latencyMs));
      if (w.__queryFails === true) return json({ title: 'busy', status: 503 }, 503);
      const least = Number((JSON.parse(String(init?.body)) as { filters: { v: string }[] }).filters[0]?.v);
      const rowKeys = range(0, config.rows).filter((item) => Number(item.c[3]) >= least).map((item) => item.k);
      return json({ viewToken: `v1:${String(rowKeys.length)}`, matched: rowKeys.length, total: config.rows, rowKeys, groups: [], totals: {}, watermark: null });
    }
    if (url.pathname === `/api/v1/documents/${String(config.documentId)}/cells` && method === 'PATCH') {
      const body = JSON.parse(String(init?.body)) as { rows: PagingProbe['__patches'] };
      w.__patches.push(...body.rows);
      const rowVersions: Record<string, string> = {};
      for (const patched of body.rows) {
        for (const cell of patched.cells) if (cell.columnCode === 'QTY') stored.set(patched.rowKey, String(cell.value));
        versions.set(patched.rowKey, (versions.get(patched.rowKey) ?? 0) + 1);
        rowVersions[patched.rowKey] = `v${String(versions.get(patched.rowKey))}`;
      }
      return json({ appliedCells: body.rows.length, rowVersions, validation: [] });
    }
    if (url.pathname.startsWith(base)) return json({ title: 'not in the stand' }, 404);
    if (/\/(registries|units)$/.test(url.pathname)) return json([]);
    if (/\/api\/v1\/me$/.test(url.pathname)) {
      return json({
        userId: 9_001, userName: 'stand', language: 'en', permissions: ['Registry.View'], denies: [], grants: {},
        mustChangePassword: false, isSimulation: false, simulatedForUserId: null,
      });
    }
    if (/\/me\/preferences$/.test(url.pathname)) return json([]);

    return original(input, init);
  };
}

const probe = (page: Page) =>
  page.evaluate(() => {
    const w = window as unknown as PagingProbe;
    return { patches: w.__patches, reads: w.__reads };
  });

/** A data cell by absolute row (`data-rgrow`) and column (0 CODE, 1 QTY). */
const cell = (page: Page, row: number, col: number) =>
  page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="${String(col)}"][data-rgrow="${String(row)}"]`);

test('paging: 5 000 rows open with one request, the end fills in after a jump, an edit far down is saved', async ({ page }) => {
  await page.addInitScript(installPagingStand, { documentId: 9_001, tableInstanceId: 9_001, rows: Rows, pageRows: PageRows, latencyMs: PageLatencyMs });
  await page.goto(DocStand);

  await expect(cell(page, 0, 0)).toHaveText('C1', { timeout: 30_000 });
  const opened = await probe(page);
  expect(opened.reads.filter((read) => read.includes('/compact'))).toHaveLength(1);
  expect(opened.reads.some((read) => /\/tables\/9001(\/compact)?$/.test(read.split(' ')[1] ?? ''))).toBe(false);

  // Before the jump only the top of the table is read (page 0 beyond the open's rows, its neighbour) - never the rest. The pause
  // lets the neighbour prefetch (80 ms after the viewport settles) start, so it is not counted as a read of the jump.
  await page.waitForTimeout(500);
  const beforeJump = await probe(page);
  for (const read of beforeJump.reads.filter((r) => r.includes('/rows?'))) expect(Number(/from=(\d+)/.exec(read)?.[1])).toBeLessThan(2 * PageRows);

  // Jump to the end: the grid is full-length at once (no waiting for rows), the rows in view are read and fill in.
  await page.locator('revo-grid').evaluate(async (grid, last) => {
    await (grid as unknown as { scrollToRow: (row: number) => Promise<void> }).scrollToRow(last);
  }, Rows - 1);
  await expect(cell(page, Rows - 1, 0)).toHaveText(`C${String(Rows)}`, { timeout: 10_000 });
  await expect(page.locator('revo-grid .rgCell.ecr-cell-placeholder')).toHaveCount(0, { timeout: 10_000 });

  const afterJump = await probe(page);
  const pageReads = afterJump.reads.slice(beforeJump.reads.length).filter((read) => read.includes('/rows?'));
  // Only pages near the end - never the thousands of rows it flew past, never the whole slice.
  expect(pageReads.length).toBeGreaterThan(0);
  expect(pageReads.length).toBeLessThanOrEqual(6);
  for (const read of pageReads) expect(Number(/from=(\d+)/.exec(read)?.[1])).toBeGreaterThanOrEqual(Rows - 4 * PageRows);

  // An edit of a row far down: saved with ITS version, one PATCH.
  const target = Rows - 10;
  await cell(page, target, 1).click();
  await page.keyboard.type('77');
  await page.keyboard.press('Enter');

  await expect.poll(async () => (await probe(page)).patches.map((row) => `${row.rowKey}@${String(row.baseVersion)}=${row.cells.map((c) => `${c.columnCode}:${String(c.value)}`).join(',')}`), { timeout: 10_000 }).toEqual([
    `R${String(target + 1)}@v0=QTY:77`,
  ]);
  await expect(cell(page, target, 1)).toHaveText('77');
});

test('paging: a placeholder row is grey and not editable until its page lands', async ({ page }) => {
  // A slow server: the placeholders stay long enough to try them.
  await page.addInitScript(installPagingStand, { documentId: 9_001, tableInstanceId: 9_001, rows: Rows, pageRows: PageRows, latencyMs: 3_000 });
  await page.goto(DocStand);
  await expect(cell(page, 0, 0)).toHaveText('C1', { timeout: 30_000 });

  await page.locator('revo-grid').evaluate(async (grid) => {
    await (grid as unknown as { scrollToRow: (row: number) => Promise<void> }).scrollToRow(2_500);
  });
  const placeholder = cell(page, 2_500, 1);
  await expect(placeholder).toHaveClass(/ecr-cell-placeholder/, { timeout: 5_000 });

  await placeholder.dblclick();
  await page.keyboard.type('5');
  await page.keyboard.press('Enter');
  await page.waitForTimeout(800);
  expect((await probe(page)).patches).toEqual([]);

  // The page lands: the row is real and editable.
  await expect(cell(page, 2_500, 0)).toHaveText('C2501', { timeout: 10_000 });
});

for (const width of [1366, 1600]) {
  test(`paging: the states of a filter on a long table do not move the grid — ${String(width)} px`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    await page.addInitScript(installPagingStand, { documentId: 9_001, tableInstanceId: 9_001, rows: Rows, pageRows: PageRows, latencyMs: 1_000 });
    await page.addInitScript(() => {
      (window as unknown as PagingProbe).__queryFails = true;
      window.sessionStorage.setItem('ecr.tq.9001', JSON.stringify({ filters: [{ col: 'QTY', op: 'ge', v: '4000' }], sort: [] }));
    });
    await page.goto(DocStand);
    const top = async (): Promise<number> => (await page.locator('revo-grid').first().boundingBox())!.y;
    const tops: Record<string, number> = {};

    // The filter kept from the session cannot be run: «not applied» with a retry, in the filter's line, not in the toolbar.
    const retry = page.locator('[data-tq-rows] [data-tq-retry]');
    await expect(retry).toBeVisible({ timeout: 30_000 });
    await expect(page.locator('[data-grid-toolbar] [data-tq-add]')).toBeVisible();
    await expect(page.locator('[data-grid-toolbar] [data-tq-retry]')).toHaveCount(0);
    tops['not applied'] = await top();

    await page.evaluate(() => { (window as unknown as PagingProbe).__queryFails = false; });
    await retry.click();
    await expect(page.locator('[data-table-query-bar][aria-busy="true"]')).toBeVisible();
    tops['applying'] = await top();
    await expect(cell(page, 0, 0)).toHaveText('C4000', { timeout: 10_000 });
    tops['applied'] = await top();

    // An edited row that no longer matches stays, with «Refresh» in the same line.
    await cell(page, 0, 1).click();
    await page.keyboard.type('5');
    await page.keyboard.press('Enter');
    await expect(page.locator('[data-tq-rows] [data-tq-refresh]')).toBeVisible({ timeout: 10_000 });
    tops['no longer matches'] = await top();

    const calm = tops['applied'];
    for (const [state, y] of Object.entries(tops)) expect(Math.abs(y - calm), `${state}: ${JSON.stringify(tops)}`).toBeLessThanOrEqual(1);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), 'no horizontal page scroll').toBe(true);
  });
}

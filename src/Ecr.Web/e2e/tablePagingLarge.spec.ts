import { inflateRawSync } from 'node:zlib';
import { expect, test, type APIResponse, type Page } from '@playwright/test';
import { signIn } from './multiSheet';

/**
 * doc-server-paging AC-E2E: a synthetic 6 500-row document in the REAL grid against the live stand.
 * Path: open (one paged request, never the whole table) → scroll to the end (the placeholders fill with the last rows) →
 * edit a row far down (saved, keyed by rowKey) → export is still the full server-side export (every row, the edit
 * included) → filter on «Apply» (server query on a table larger than one page) → clear.
 *
 * Arrange is API only, like `excelImportRoundTrip.spec.ts`: own template (one Dynamic table, 20 columns, so a page holds
 * `CellBudget / 20` rows and the table spans many pages), project, document; the 6 500 rows are created by `PATCH /cells`
 * in batches of 500 (BaseVersion null = create, R-B2). Synthetic values only: NAME `Item 00001`…, QTY = the row number,
 * CAT one of three words.
 *
 * Without a stand - skipped. Stand: `tools/e2e-stand.ps1`.
 */
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const Rows = 6500;
const Batch = 500;
const ExtraColumns = 17;
const Categories = ['alpha', 'beta', 'gamma'] as const;

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

function column(ordinal: number, code: string, dataType: string): Record<string, unknown> {
  return {
    headerL10n: { en: code },
    ordinal,
    dataType,
    isRequired: false,
    isReadOnly: false,
    isHidden: false,
    precision: dataType === 'String' ? null : 18,
    scale: dataType === 'String' ? null : 2,
    defaultValue: null,
    displayFormat: null,
    lookupFilter: null,
    lookupRegistryDefId: null,
    styleId: null,
    unitId: null,
  };
}

const rowKeyOf = (n: number): string => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const nameOf = (n: number): string => `Item ${String(n).padStart(5, '0')}`;

interface Arranged {
  documentId: number;
  periodKey: number;
  tableInstanceId: number;
}

interface Slice {
  rows: { rowKey: string; cells: Record<string, unknown> }[];
}

async function xsrf(page: Page): Promise<Record<string, string>> {
  const token = (await page.context().cookies()).find((c) => c.name === 'XSRF-TOKEN')?.value;
  return token === undefined ? {} : { 'X-XSRF-TOKEN': decodeURIComponent(token) };
}

async function arrange(page: Page): Promise<Arranged> {
  const stamp = String(Date.now());
  const template = await ok<{ templateId: number }>(
    await page.request.post('/api/v1/templates', { data: { code: `E2EPg${stamp}`, nameL10n: { en: `E2E paging ${stamp}` } } }),
    'template',
  );
  const version = await ok<{ versionId: number }>(
    await page.request.post(`/api/v1/templates/${String(template.templateId)}/versions`, {
      data: { versionNumber: '1.0.0.0', cloneFromVersionId: null },
    }),
    'template version',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(
    await page.request.put(`${base}/sheets/S1`, {
      data: { nameL10n: { en: 'Sheet 1' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null },
    }),
    'sheet',
  );
  const table = await ok<{ id: number }>(
    await page.request.put(`${base}/sheets/S1/tables/T1`, {
      data: { nameL10n: { en: 'Large table' }, ordinal: 0, layoutKind: 'Static', rowMode: 'Dynamic', maxDynamicRows: null },
    }),
    'table',
  );
  const columns: [string, string][] = [
    ['NAME', 'String'],
    ['QTY', 'Decimal'],
    ['CAT', 'String'],
    ...Array.from({ length: ExtraColumns }, (_, i): [string, string] => [`C${String(i + 4).padStart(2, '0')}`, 'Decimal']),
  ];
  for (const [index, [code, dataType]] of columns.entries()) {
    await ok(
      await page.request.put(`${base}/tables/${String(table.id)}/columns/${code}`, { data: column(index, code, dataType) }),
      `column ${code}`,
    );
  }
  await ok(await page.request.post(`${base}/publish`, { data: { reason: 'e2e: doc-server-paging 6 500 rows' } }), 'publish');

  const policies = await ok<{ id: number; code: string }[]>(await page.request.get('/api/v1/projects/period-policies'), 'period policies');
  const policy = policies.find((item) => item.code === 'ECR-Standard') ?? policies[0];
  const project = await ok<{ projectId: number }>(
    await page.request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy', // AC-35: a new project starts in owner mode; this world relies on role grants
        code: `E2EPgPrj${stamp}`,
        nameL10n: { en: `E2E paging ${stamp}` },
        periodKind: 'Monthly',
        timeZoneId: 'UTC',
        templateVersionId: version.versionId,
        periodPolicyId: policy?.id,
        year: new Date().getUTCFullYear(),
      },
    }),
    'project',
  );
  await ok(await page.request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'activate project');
  const structure = await ok<{ sheets: { id: number }[] }>(await page.request.get(`${base}/structure`), 'structure');
  const document = await ok<{ documentId: number }>(
    await page.request.post('/api/v1/documents', {
      data: { projectId: project.projectId, sheetDefIds: [structure.sheets[0]?.id ?? 0], templateVersionId: version.versionId },
    }),
    'document',
  );
  const calendar = await ok<{ periods: { periodKey: number; state: string }[] }>(
    await page.request.get(`/api/v1/projects/${String(project.projectId)}/periods`),
    'calendar',
  );
  const periodKey = (calendar.periods.find((item) => item.state === 'Open') ?? calendar.periods[0])?.periodKey ?? 0;
  const tables = await ok<{ tableInstanceId: number }[]>(
    await page.request.get(`/api/v1/documents/${String(document.documentId)}/tables?periodKey=${String(periodKey)}`),
    'document tables',
  );
  const arranged: Arranged = { documentId: document.documentId, periodKey, tableInstanceId: tables[0]?.tableInstanceId ?? 0 };
  expect(arranged.tableInstanceId, 'table instance').toBeGreaterThan(0);

  // 6 500 new rows, 500 per PATCH (sequential: the dynamic-row limit is checked under the sheet lock).
  for (let first = 1; first <= Rows; first += Batch) {
    const rows = Array.from({ length: Math.min(Batch, Rows - first + 1) }, (_, i) => {
      const n = first + i;
      return {
        rowKey: rowKeyOf(n),
        baseVersion: null,
        cells: [
          { columnCode: 'NAME', value: nameOf(n), isEmpty: false },
          { columnCode: 'QTY', value: String(n), isEmpty: false },
          { columnCode: 'CAT', value: Categories[n % Categories.length], isEmpty: false },
        ],
      };
    });
    await ok(
      await page.request.patch(`/api/v1/documents/${String(arranged.documentId)}/cells`, {
        data: { tableInstanceId: arranged.tableInstanceId, periodKey, origin: 'UserEdit', rows },
        headers: await xsrf(page),
        timeout: 120_000,
      }),
      `rows ${String(first)}..${String(first + rows.length - 1)}`,
    );
  }

  return arranged;
}

/** The whole table through the API (an API consumer may still read it; the grid never does). */
const sliceOf = async (page: Page, a: Arranged): Promise<Slice> =>
  ok<Slice>(await page.request.get(`/api/v1/documents/${String(a.documentId)}/tables/${String(a.tableInstanceId)}`, { timeout: 120_000 }), 'slice');

async function exportWorkbook(page: Page, a: Arranged): Promise<Buffer> {
  const started = await ok<{ jobId: string }>(
    await page.request.post(`/api/v1/documents/${String(a.documentId)}/export`, {
      data: { includeFormulas: true, includeStyles: true, language: 'en', periodKey: a.periodKey },
      headers: await xsrf(page),
    }),
    'export',
  );
  let resultUrl = '';
  await expect
    .poll(async () => {
      const job = await ok<{ state?: string; resultUrl?: string }>(
        await page.request.get(`/api/v1/jobs/${encodeURIComponent(started.jobId)}`),
        'export job',
      );
      resultUrl = job.resultUrl ?? '';
      return job.state;
    }, { timeout: 180_000 })
    .toBe('Succeeded');

  const file = await page.request.get(resultUrl, { timeout: 120_000 });
  expect(file.status()).toBe(200);
  return file.body();
}

/** Text of every part of an .xlsx (zip; ClosedXML / OpenXML write «stored» and «deflate» only). */
function workbookText(book: Buffer): Map<string, string> {
  const end = book.lastIndexOf(Buffer.from([0x50, 0x4b, 0x05, 0x06]));
  const count = book.readUInt16LE(end + 10);
  let at = book.readUInt32LE(end + 16);
  const parts = new Map<string, string>();
  for (let i = 0; i < count; i += 1) {
    const method = book.readUInt16LE(at + 10);
    const size = book.readUInt32LE(at + 20);
    const nameLength = book.readUInt16LE(at + 28);
    const skip = nameLength + book.readUInt16LE(at + 30) + book.readUInt16LE(at + 32);
    const local = book.readUInt32LE(at + 42);
    const name = book.toString('utf8', at + 46, at + 46 + nameLength);
    const start = local + 30 + book.readUInt16LE(local + 26) + book.readUInt16LE(local + 28);
    const raw = book.subarray(start, start + size);
    parts.set(name, (method === 8 ? inflateRawSync(raw) : Buffer.from(raw)).toString('utf8'));
    at += 46 + skip;
  }
  return parts;
}

/**
 * A data cell by grid row. The first column (NAME) is in the pinned section (`colPinStart`) and the rest in the scrolling
 * one (`rgCol`); RevoGrid numbers `data-rgcol` from 0 in EACH section (as `gridFrozenColumns.spec.ts` reads it), so
 * col 0 = NAME (pinned), col 1 = QTY (first scrolling column). Run 50921075388 showed both sections' row-0 cells under an
 * unscoped selector: two different columns of one row, not a duplicated row.
 */
const cellAt = (page: Page, col: 0 | 1, row: number) =>
  page.locator(
    `revo-grid revogr-viewport-scroll.${col === 0 ? 'colPinStart' : 'rgCol'} revogr-data[type="rgRow"] .rgCell[data-rgcol="0"][data-rgrow="${String(row)}"]`,
  );

async function scrollToRow(page: Page, row: number): Promise<void> {
  await page.locator('revo-grid:visible').first().evaluate(async (grid, at) => {
    await (grid as unknown as { scrollToRow: (row: number) => Promise<void> }).scrollToRow(at);
  }, row);
}

test.describe('doc-server-paging: 6 500-row document', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: no stand, nothing to check. Stand: tools/e2e-stand.ps1.');

  test('tablePagingLarge: open, scroll to the end, edit far down, filter, export unchanged', async ({ page }) => {
    test.setTimeout(900_000);
    await signIn(page);
    const arranged = await arrange(page);
    const table = `/api/v1/documents/${String(arranged.documentId)}/tables/${String(arranged.tableInstanceId)}`;

    // Every table request the grid makes, to prove it never reads the whole table.
    const tableCalls: string[] = [];
    page.on('request', (request) => {
      const url = new URL(request.url());
      if (url.pathname.startsWith(table)) tableCalls.push(`${request.method()} ${url.pathname}${url.search}`);
    });
    const whole = (call: string): boolean => {
      const [, path = ''] = call.split(' ');
      const [pathname = '', search = ''] = path.split('?');
      return pathname === table || (pathname === `${table}/compact` && !new URLSearchParams(search).has('rows'));
    };

    // The rest of the table does not come until it is let through (step 1b).
    let letThrough = (): void => undefined;
    const held = new Promise<void>((resolve) => { letThrough = resolve; });
    await page.route((url) => url.pathname === `${table}/rows`, async (route) => {
      await held;
      await route.continue();
    });
    const lostReads: number[] = [];
    page.on('response', (response) => {
      if (new URL(response.url()).pathname === `${table}/rows/lost-references`) lostReads.push(response.status());
    });

    // 1. Open: the first rows are shown from one paged request.
    const opened = Date.now();
    await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.periodKey)}`);
    await expect(page.locator('revo-grid:visible').first()).toBeVisible({ timeout: 60_000 });
    await expect(cellAt(page, 0, 0)).toHaveText(nameOf(1), { timeout: 60_000 });
    console.log(`tablePagingLarge: first screen in ${String(Date.now() - opened)} ms; table calls ${JSON.stringify(tableCalls)}`);
    expect(tableCalls.filter(whole), 'the grid read the whole table').toEqual([]);

    // 1b. While the rest is still on its way: its rows are grey, the first ones stay, and the read of lost references is answered.
    await scrollToRow(page, Rows - 1);
    await expect(page.locator('revo-grid .rgCell.ecr-cell-placeholder').first()).toBeVisible();
    await scrollToRow(page, 0);
    await expect(cellAt(page, 0, 0)).toHaveText(nameOf(1));
    await expect.poll(() => lostReads, { timeout: 15_000 }).toContain(200);
    expect(lostReads.filter((status) => status !== 200)).toEqual([]);
    expect(new URL(page.url()).pathname).toBe(`/documents/${String(arranged.documentId)}`);
    letThrough();

    // 2. Scroll to the end: the placeholders there fill with the last rows (page fetch, not the whole table).
    // Diagnostics for a failure here: the `viewportscroll` events the grid emitted (the grid reads pages from them).
    await page.evaluate(() => {
      const seen: string[] = [];
      (window as unknown as { __pagingScroll: string[] }).__pagingScroll = seen;
      document.addEventListener(
        'viewportscroll',
        (event) => {
          const detail = (event as CustomEvent<{ dimension?: unknown; coordinate?: unknown }>).detail;
          seen.push(`${String(detail.dimension)}@${String(detail.coordinate)}`);
        },
        true,
      );
    });
    await scrollToRow(page, Rows - 1);
    await page.waitForTimeout(3_000);
    const scrolled = await page.evaluate(() => ({
      grids: document.querySelectorAll('revo-grid').length,
      events: (window as unknown as { __pagingScroll: string[] }).__pagingScroll.slice(-12),
      count: (window as unknown as { __pagingScroll: string[] }).__pagingScroll.length,
    }));
    console.log(`tablePagingLarge: after the jump ${JSON.stringify(scrolled)}; table calls ${JSON.stringify(tableCalls)}`);
    await expect(cellAt(page, 0, Rows - 1)).toHaveText(nameOf(Rows), { timeout: 10_000 });
    await expect(cellAt(page, 1, Rows - 1)).toContainText('6');
    await expect(page.locator('revo-grid .rgCell.ecr-cell-placeholder')).toHaveCount(0, { timeout: 10_000 });
    expect(tableCalls.some((call) => call.includes('/rows?')), `no page fetch: ${JSON.stringify(tableCalls)}`).toBe(true);

    // 3. Edit a row far down (position 6 200, not loaded before): saved under its rowKey.
    const far = 6200;
    await scrollToRow(page, far - 1);
    await expect(cellAt(page, 0, far - 1)).toHaveText(nameOf(far), { timeout: 10_000 });
    await cellAt(page, 0, far - 1).click();
    await page.keyboard.type('Edited far row');
    await page.keyboard.press('Enter');
    await expect(cellAt(page, 0, far - 1)).toHaveText('Edited far row');
    await expect
      .poll(async () => (await sliceOf(page, arranged)).rows.find((row) => row.rowKey === rowKeyOf(far))?.cells['NAME'], { timeout: 60_000 })
      .toBe('Edited far row');

    // 4. Export unchanged: the server builds the workbook from the whole table, not from the grid's pages.
    const parts = workbookText(await exportWorkbook(page, arranged));
    const text = [...parts.values()].join('\n');
    for (const n of [1, 3250, Rows - 1, Rows]) {
      expect(text, `row ${String(n)} in the workbook`).toContain(nameOf(n));
    }
    expect(text, 'the edit in the workbook').toContain('Edited far row');
    expect(text, 'the overwritten value is gone').not.toContain(`>${nameOf(far)}<`);
    const sheetRows = [...parts.entries()]
      .filter(([name]) => name.startsWith('xl/worksheets/'))
      .map(([, xml]) => (xml.match(/<(?:\w+:)?row[\s>]/g) ?? []).length);
    expect(Math.max(...sheetRows), `worksheet rows ${JSON.stringify(sheetRows)}`).toBeGreaterThanOrEqual(Rows);

    // 5. Filter on Apply (QTY > 6 400): the 100 last rows match, counted over the WHOLE table (server query on a table
    // larger than one page). Last, because it needs the query bar (#1416) and the server query (paging part 4).
    // The button stands in the grid toolbar (#1474); the bar exists only while a filter is set.
    const bar = page.locator('[data-table-query-bar]');
    await page.locator('[data-grid-toolbar] [data-tq-add]').click();
    await page.locator('[data-tq-column="QTY"]').click();
    await page.locator('[data-tq-operator]').selectOption('gt');
    await page.locator('[data-tq-value]').fill('6400');
    await page.locator('[data-tq-apply]').click();
    await expect(bar.locator('[data-tq-count]')).toContainText('100', { timeout: 10_000 });
    // The table stays where it was scrolled to (the end, step 3), as a short one does: the first match is looked for at the top.
    await expect(cellAt(page, 0, 99)).toHaveText(nameOf(Rows), { timeout: 10_000 });
    await scrollToRow(page, 0);
    await expect(cellAt(page, 0, 0)).toHaveText(nameOf(6401), { timeout: 10_000 });
    await bar.locator('[data-tq-clear]').click();
    await expect(cellAt(page, 0, 0)).toHaveText(nameOf(1), { timeout: 10_000 });
    expect(tableCalls.filter(whole), 'the grid read the whole table').toEqual([]);
  });
});

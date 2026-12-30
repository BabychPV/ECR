import { expect, test, type APIRequestContext, type Page } from '@playwright/test';
import { submitWhenRecalcDone } from './calcIdle';
import { openDocumentMore } from './documentMore';
import { ok, OwnWorld, signedInAsAdmin, type OwnVersion } from './ownWorld';

/**
 * FR-5.22: "More" - "Compare versions" of a document against the real server. A sheet is submitted, changed and submitted again: the comparison shows the
 * changed row and only it. And a reader whose role had a table closed in the version of the template the numbers were submitted in is told that rows may
 * be missing: the move and the grants are real, no answer is held.
 */
const Enabled = (process.env['ECR_E2E_DOCUMENT'] ?? '') !== '';
const Rows = ['R1', 'R2', 'R3'] as const;

interface Slice {
  readonly tableInstanceId: number;
  readonly rows: readonly { readonly rowKey: string; readonly rowVersion: string }[];
}

interface OwnDocument {
  readonly projectId: number;
  readonly documentId: number;
  readonly periodKey: number;
  readonly sheetDefId: number;
}

/** One sheet with the tables OPEN and SHUT, three rows and a number in each. */
async function twoTables(api: APIRequestContext, world: OwnWorld): Promise<OwnVersion> {
  const version = await world.template();
  await ok(await api.put(`${version.base}/sheets/S1`, { data: { nameL10n: { en: 'Sheet 1' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
  for (const [ordinal, code] of ['OPEN', 'SHUT'].entries()) {
    const { id } = await ok<{ id: number }>(
      await api.put(`${version.base}/sheets/S1/tables/${code}`, {
        data: { nameL10n: { en: `Table ${code}` }, ordinal, layoutKind: 'PerPeriodInstance', rowMode: 'Fixed', maxDynamicRows: null },
      }), `table ${code}`);
    await ok(
      await api.put(`${version.base}/tables/${String(id)}/columns/VOLUME`, {
        data: {
          headerL10n: { en: 'Volume' }, ordinal: 0, dataType: 'Decimal', isRequired: false, isReadOnly: false, isHidden: false, precision: 18, scale: 4,
          defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null,
        },
      }), 'column');
    for (const [index, row] of Rows.entries()) {
      await ok(
        await api.put(`${version.base}/tables/${String(id)}/rows/${row}`, {
          data: { labelL10n: { en: `Unit ${String(index + 1)}` }, ordinal: index + 1, rowKind: 'Item', parentRowKey: null, isReadOnly: false },
        }), `row ${row}`);
    }
  }
  await world.publish(version.base);

  return version;
}

/** Writes numbers into the rows of a table, as the grid does. */
async function write(api: APIRequestContext, own: OwnDocument, tableCode: string, numbers: Readonly<Record<string, number>>): Promise<void> {
  const document = `/api/v1/documents/${String(own.documentId)}`;
  const period = `periodKey=${String(own.periodKey)}`;
  const tables = await ok<{ tableCode: string; tableInstanceId: number }[]>(await api.get(`${document}/tables?${period}`), 'tables');
  const instance = tables.find((table) => table.tableCode === tableCode)?.tableInstanceId;
  const slice = await ok<Slice>(await api.get(`${document}/tables/${String(instance)}?${period}`), `rows of ${tableCode}`);
  await ok(
    await api.patch(`${document}/cells`, {
      data: {
        tableInstanceId: slice.tableInstanceId, periodKey: own.periodKey, origin: 'UserEdit',
        rows: Object.entries(numbers).map(([rowKey, value]) => ({
          rowKey, baseVersion: slice.rows.find((row) => row.rowKey === rowKey)?.rowVersion ?? null, cells: [{ columnCode: 'VOLUME', value: String(value), isEmpty: false }],
        })),
      },
    }), `numbers of ${tableCode}`);
}

/** Submits the sheet and gives the version that this makes. */
async function submit(api: APIRequestContext, own: OwnDocument): Promise<number> {
  const answer = await submitWhenRecalcDone(api, own.documentId, { sheetDefId: own.sheetDefId, periodKey: own.periodKey, acknowledgeWarnings: true });
  expect(answer.status(), `submit: ${await answer.text()}`).toBe(204);
  const versions = await ok<{ versionId: number }[]>(await api.get(`/api/v1/documents/${String(own.documentId)}/versions?periodKey=${String(own.periodKey)}`), 'versions');

  // The newest first.
  return versions[0]?.versionId ?? 0;
}

async function reopen(api: APIRequestContext, own: OwnDocument): Promise<void> {
  await ok(
    await api.post(`/api/v1/documents/${String(own.documentId)}/reopen`, { data: { sheetDefId: own.sheetDefId, periodKey: own.periodKey, reason: 'e2e: a correction' } }), 'reopen');
}

/** Opens the comparison as a person does, and compares `from` with `to`. */
async function compare(page: Page, own: OwnDocument, from: number, to: number | 'current'): Promise<void> {
  await page.goto(`/documents/${String(own.documentId)}?periodKey=${String(own.periodKey)}`);
  await openDocumentMore(page);
  await page.getByRole('menuitem', { name: 'Compare versions' }).click();
  const dialog = page.getByRole('dialog', { name: 'Compare versions' });
  await dialog.getByLabel('From version').selectOption(String(from), { timeout: 60_000 });
  await dialog.getByLabel('To version').selectOption(String(to));
  await dialog.getByRole('button', { name: 'Compare', exact: true }).click();
  await expect(page.getByTestId('document-compare-result')).toBeVisible({ timeout: 60_000 });
}

/** The changed rows on the screen: row, column, was, became. */
const changes = (page: Page): Promise<string[]> =>
  page.getByTestId('document-compare-changes').locator('tbody tr').evaluateAll((rows) =>
    rows.map((row) => [...row.querySelectorAll('td')].map((cell) => (cell.textContent ?? '').trim().replace(/([.,]\d*?)0+$/, '$1').replace(/[.,]$/, '')).join(' ')));

test.describe('Comparison of submitted versions', () => {
  test.skip(!Enabled, 'ECR_E2E_OPTIONAL: no stand. Stand: tools/e2e-stand.ps1.');
  test.describe.configure({ timeout: 300_000 });

  test('a row that was changed between two submissions is shown, and only it', async ({ browser }) => {
    const admin = await signedInAsAdmin(browser);
    const api = admin.request;
    const world = new OwnWorld(browser, api, 'Cmp');
    try {
      const own = await world.document((await twoTables(api, world)).versionId);
      await write(api, own, 'OPEN', { R1: 11, R2: 22, R3: 33 });
      const first = await submit(api, own);
      await reopen(api, own);
      await write(api, own, 'OPEN', { R2: 27 });
      const second = await submit(api, own);
      expect(second, 'the second submission made no version').not.toBe(first);

      await compare(admin, own, first, second);
      expect(await changes(admin)).toEqual(['R2 VOLUME 22 27']);
      for (const other of ['document-compare-added', 'document-compare-removed', 'document-compare-may-miss', 'document-compare-truncated']) {
        await expect(admin.getByTestId(other), other).toHaveCount(0);
      }
    } finally {
      await world.remove();
      await admin.context().close();
    }
  });

  test('a reader who had a table closed when it was submitted is told that rows may be missing', async ({ browser }) => {
    const admin = await signedInAsAdmin(browser);
    const api = admin.request;
    const world = new OwnWorld(browser, api, 'CmpMiss');
    try {
      const older = await twoTables(api, world);
      const own = await world.document(older.versionId);
      await write(api, own, 'OPEN', { R1: 11, R2: 22 });
      await write(api, own, 'SHUT', { R1: 41, R2: 52 });
      const submitted = await submit(api, own);
      await reopen(api, own);
      await write(api, own, 'OPEN', { R2: 27 });
      await write(api, own, 'SHUT', { R2: 57 });

      const newer = await world.copyOf(older);
      await world.publish(newer.base);
      await ok(await api.post(`/api/v1/documents/${String(own.documentId)}/migrate-version`, { data: { targetVersionId: newer.versionId, mode: 'Safe', dryRun: false } }), 'move to the newer version');
      // For some seconds more the server refuses to read the project (409, "is being moved"); a page opened then stays empty.
      await expect
        .poll(async () => (await api.get(`/api/v1/documents/${String(own.documentId)}?periodKey=${String(own.periodKey)}`)).status(), {
          message: 'the document can not be read after the move', timeout: 90_000,
        })
        .toBe(200);

      // Closed in the older version only. After the move: it carries what a role may not see over to the newer version.
      const structure = await ok<{ sheets: { tables: { id: number; code: string }[] }[] }>(await api.get(`${older.base}/structure`), 'structure');
      const shut = structure.sheets.flatMap((sheet) => sheet.tables).find((table) => table.code === 'SHUT')?.id ?? 0;
      const role = await world.role('reads', ['Document.View']);
      await world.grant(role.id, [
        { resourceKind: 'Project', resourceId: own.projectId, level: 'Read', isDeny: false },
        { resourceKind: 'Table', resourceId: shut, level: 'Read', isDeny: true },
      ]);
      const reader = await world.person('reads', role.code);

      await compare(reader, own, submitted, 'current');
      const notice = reader.getByTestId('document-compare-may-miss');
      await expect(notice).toContainText('Not everything is shown');
      await expect(notice).toContainText('Some rows may not be listed here.');
      expect(await changes(reader)).toEqual(['R2 VOLUME 22 27']);
      await expect(reader.getByTestId('document-compare-result')).not.toContainText('SHUT');
      await reader.context().close();

      // Who is shown everything gets the row of the other table too, and no notice.
      await compare(admin, own, submitted, 'current');
      expect((await changes(admin)).sort()).toEqual(['R2 VOLUME 22 27', 'R2 VOLUME 52 57']);
      await expect(admin.getByTestId('document-compare-may-miss')).toHaveCount(0);
    } finally {
      await world.remove();
      await admin.context().close();
    }
  });
});

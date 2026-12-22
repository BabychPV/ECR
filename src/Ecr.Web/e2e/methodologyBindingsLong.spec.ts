import { randomBytes } from 'node:crypto';
import { expect, test, type Page } from '@playwright/test';
import { createEditor, Editor, editorContext, ok } from './missingInputsFixture';

/**
 * perf-methodology-bindings-list: the bindings panel of a methodology with 300 bindings, on the live stand.
 *   1. the panel draws 100 rows and says «Showing 100 of 300»; the page is not filled with the rest;
 *   2. «Load more» adds 100, scrolling to the end adds the last 100; the order is the order of the API;
 *   3. a row of the last portion opens in the edit form with its own column and output.
 *
 * The bindings are real: a template with 10 calculated columns, a script with 30 outputs, 300 saved bindings. The template, the
 * draft and the user stay on the disposable stand, as in `missingInputsFixture.ts`.
 *
 * Run (stand: `tools/e2e-stand.ps1`): `npx playwright test -g "Methodology bindings: a long list"`.
 */
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const Columns = 10;
const Outputs = 30;
const Total = Columns * Outputs;
const Portion = 100;
const TableCode = 'TBIND';

interface Binding {
  readonly columnCode: string | null;
  readonly outputCode: string;
}

const two = (n: number): string => String(n).padStart(2, '0');

async function signIn(page: Page, userName: string, password: string): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'the sign-in page was not drawn').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(userName);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

/** A published template with calculated columns C01…C10; returns their ids. */
async function calculatedColumns(page: Page, templateCode: string): Promise<number[]> {
  const template = await ok<{ templateId: number }>(
    await page.request.post('/api/v1/templates', { data: { code: templateCode, nameL10n: { en: templateCode } } }),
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
    await page.request.put(`${base}/sheets/S1/tables/${TableCode}`, {
      data: { nameL10n: { en: 'Bound table' }, ordinal: 0, layoutKind: 'PerPeriodInstance', rowMode: 'Dynamic', maxDynamicRows: null },
    }),
    'table',
  );
  const codes = Array.from({ length: Columns }, (_, i) => `C${two(i + 1)}`);
  for (const [ordinal, code] of ['A', ...codes].entries()) {
    await ok(
      await page.request.put(`${base}/tables/${String(table.id)}/columns/${code}`, {
        data: {
          headerL10n: { en: code },
          ordinal,
          dataType: code === 'A' ? 'Decimal' : 'Calculated',
          isRequired: false,
          isReadOnly: false,
          isHidden: false,
          precision: null,
          scale: null,
          defaultValue: null,
          displayFormat: null,
          lookupFilter: null,
          lookupRegistryDefId: null,
          styleId: null,
          unitId: null,
        },
      }),
      `column ${code}`,
    );
  }
  const structure = await ok<{ sheets: { tables: { columns: { id: number; code: string }[] }[] }[] }>(
    await page.request.get(`${base}/structure`),
    'template structure',
  );
  const columns = structure.sheets[0]?.tables[0]?.columns ?? [];
  await ok(await page.request.post(`${base}/publish`, { data: { reason: 'e2e: a long list of bindings' } }), 'template publish');

  return codes.map((code) => columns.find((column) => column.code === code)?.id ?? 0);
}

test.describe('Methodology bindings: a long list', () => {
  test.describe.configure({ timeout: 300_000 });

  test('draws 100 of 300, adds the rest on demand in the order of the API, and edits a row of the last portion', async ({ page, browser }, testInfo) => {
    if (PeriodKey === '') throw new Error('no stand: ECR_E2E_PERIOD is not set (tools/e2e-stand.ps1)');
    await page.setViewportSize({ width: 1440, height: 900 });
    await signIn(page, 'e2e-admin', 'E2E-Adm1n-Work-2026!');

    const stamp = `${Date.now().toString(36)}${randomBytes(2).toString('hex')}`.toUpperCase();
    const templateCode = `E2EBind${stamp}`;
    const columnIds = await calculatedColumns(page, templateCode);
    expect(columnIds.filter((id) => id > 0), 'ids of the calculated columns').toHaveLength(Columns);

    await createEditor(page, browser);
    const editor = await editorContext(browser, Editor.password);
    let methodologyId = 0;
    let expected: Binding[] = [];
    try {
      const methodology = await ok<{ id: number }>(
        await editor.request.post('/api/v1/methodologies', {
          data: { code: `E2EBIND_${stamp}`, group: null, kind: 'DataDriven', nameL10n: { en: `E2E bindings ${stamp}` } },
        }),
        'methodology',
      );
      methodologyId = methodology.id;
      const base = `/api/v1/methodologies/${String(methodologyId)}`;
      const draft = await ok<{ id: number }>(
        await editor.request.post(`${base}/versions`, {
          data: { versionNumber: '1.0', copyFromVersionId: null, level: 'Configuration', engine: 'Script' },
        }),
        'methodology draft',
      );
      const outputs = Array.from({ length: Outputs }, (_, i) => `OUT${two(i + 1)}`);
      const script = await ok<{ diagnostics: unknown[] }>(
        await editor.request.put(`${base}/versions/${String(draft.id)}/script`, {
          data: { text: [`rows from ${templateCode}.${TableCode};`, ...outputs.map((code, i) => `output ${code} : t = row.A * ${String(i + 1)};`)].join('\n') },
        }),
        'methodology script',
      );
      expect(script.diagnostics, 'script diagnostics').toEqual([]);

      for (const columnId of columnIds) {
        for (const code of outputs) {
          await ok(
            await editor.request.put(`${base}/bindings/${String(columnId)}/${code}`, { data: { matchJson: '{}', isActive: true } }),
            `binding ${String(columnId)}/${code}`,
          );
        }
      }
      expected = await ok<Binding[]>(await editor.request.get(`${base}/bindings`), 'bindings');
    } finally {
      await editor.close();
    }
    expect(expected, 'bindings the server returns').toHaveLength(Total);

    // The stand administrator has no Calculation.EditRule, so the page is opened by the methodologist.
    await page.context().clearCookies();
    await signIn(page, Editor.userName, Editor.password);
    await page.goto(`/admin/methodologies/${String(methodologyId)}/versions`);

    const section = page.locator('[data-section="bindings"]');
    const rows = section.locator('tbody tr');
    const status = section.locator('[data-infinite-status]');
    await expect(rows).toHaveCount(Portion, { timeout: 30_000 });
    await expect(status).toHaveText(`Showing ${String(Portion)} of ${String(Total)}`);
    await testInfo.attach('first-portion', { body: await page.screenshot(), contentType: 'image/png' });

    // The press goes to the button without scrolling to it: scrolling alone adds rows too (next step).
    await section.locator('[data-load-more]').dispatchEvent('click');
    await expect(rows).toHaveCount(2 * Portion);
    await expect(status).toHaveText(`Showing ${String(2 * Portion)} of ${String(Total)}`);

    await status.scrollIntoViewIfNeeded();
    await expect(rows).toHaveCount(Total);
    await expect(status).toHaveText(`All ${String(Total)} shown`);
    await expect(section.locator('[data-load-more]')).toHaveCount(0);

    const drawn = await rows.evaluateAll((list) =>
      list.map((row) => `${row.children[1]?.textContent ?? ''}/${row.children[2]?.textContent ?? ''}`),
    );
    expect(drawn).toEqual(expected.map((item) => `${item.columnCode ?? ''}/${item.outputCode}`));

    const last = expected[Total - 1];
    await rows.last().getByRole('button').click();
    const dialog = page.getByRole('dialog');
    await expect(dialog).toBeVisible();
    await expect(dialog.getByRole('textbox', { name: /output/i }).first()).toHaveValue(last?.outputCode ?? '');
    await testInfo.attach('last-row-edit', { body: await page.screenshot(), contentType: 'image/png' });
  });
});

import { randomBytes } from 'node:crypto';
import { expect, test, type Page } from '@playwright/test';
import { createEditor, Editor, editorContext, ok } from './missingInputsFixture';

/**
 * ms-bindings-summary: the bindings of a methodology on the live stand, with invented data.
 *   1. two outputs stand in the columns the program would connect itself: the page says so in one line and names the output that
 *      has no column;
 *   2. bindings added by hand (another name, a condition, a switched-off one) are lines of their own; «Show» opens exactly its rows;
 *   3. the full list: pages, search, Edit;
 *   4. nothing sticks out sideways at 1366 and 1600 px.
 *
 * Run (stand: `tools/e2e-stand.ps1`): `npx playwright test -g "Methodology bindings: the summary"`.
 */
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const Months = 12;
/** Outputs bound by hand to twelve columns each: enough rows for a second page. */
const Extra = 9;
/** As long as the codes of real templates: it must not break inside. */
const TableCode = 'T9_02_EMISSIONS_LONG';

const two = (n: number): string => String(n).padStart(2, '0');

interface BindingPage {
  readonly items: { readonly state: string; readonly binding: { readonly outputCode: string } }[];
  readonly totalCount: number;
}

async function signIn(page: Page, userName: string, password: string): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'the sign-in page was not drawn').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(userName);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

/** A published template: columns named like two outputs and twelve with other names; returns column ids by code. */
async function publishedTemplate(page: Page, templateCode: string): Promise<Map<string, number>> {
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
  const codes = ['A', 'OUT_A', 'OUT_B', ...Array.from({ length: Months }, (_, i) => `C${two(i + 1)}`)];
  for (const [ordinal, code] of codes.entries()) {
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
  await ok(await page.request.post(`${base}/publish`, { data: { reason: 'e2e: bindings of a methodology' } }), 'template publish');

  return new Map((structure.sheets[0]?.tables[0]?.columns ?? []).map((column) => [column.code, column.id]));
}

/** The page has no sideways scroll, and no cell of the section is cut off by the window, no code breaks inside. */
async function fits(page: Page, width: number): Promise<void> {
  await page.setViewportSize({ width, height: 900 });
  const over = await page.evaluate(() => {
    const section = document.querySelector('[data-section="bindings"]');
    const cells = [...(section?.querySelectorAll('td, th, button') ?? [])];
    return {
      page: document.documentElement.scrollWidth - document.documentElement.clientWidth,
      broken: [...(section?.querySelectorAll('[data-code]') ?? [])].filter((code) => code.getClientRects().length > 1).length,
      cut: cells.filter((cell) => cell.getBoundingClientRect().right > document.documentElement.clientWidth).length,
    };
  });
  expect(over, `at ${String(width)} px`).toEqual({ page: 0, broken: 0, cut: 0 });
}

test.describe('Methodology bindings: the summary', () => {
  test.describe.configure({ timeout: 300_000 });

  test('one line for the automatic part, lines for the rest, the full list on request', async ({ page, browser }, testInfo) => {
    if (PeriodKey === '') throw new Error('no stand: ECR_E2E_PERIOD is not set (tools/e2e-stand.ps1)');
    await page.setViewportSize({ width: 1366, height: 900 });
    await signIn(page, 'e2e-admin', 'E2E-Adm1n-Work-2026!');

    const stamp = `${Date.now().toString(36)}${randomBytes(2).toString('hex')}`.toUpperCase();
    const templateCode = `E2ESum${stamp}`;
    const columns = await publishedTemplate(page, templateCode);

    await createEditor(page, browser);
    const editor = await editorContext(browser, Editor.password);
    let methodologyId = 0;
    let everything: BindingPage | undefined;
    try {
      const methodology = await ok<{ id: number }>(
        await editor.request.post('/api/v1/methodologies', {
          data: { code: `E2ESUM_${stamp}`, group: null, kind: 'DataDriven', nameL10n: { en: `E2E bindings ${stamp}` } },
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
      const extra = Array.from({ length: Extra }, (_, i) => `OUT_X${two(i + 1)}`);
      const outputs = ['OUT_A', 'OUT_B', 'OUT_NONE', ...extra];
      const script = await ok<{ diagnostics: unknown[] }>(
        await editor.request.put(`${base}/versions/${String(draft.id)}/script`, {
          data: {
            text: [
              `rows from ${templateCode}.${TableCode};`,
              ...outputs.map((code, i) => `output ${code} : t = row.A * ${String(i + 1)};`),
            ].join('\n'),
          },
        }),
        'methodology script',
      );
      expect(script.diagnostics, 'script diagnostics').toEqual([]);

      // The same bindings the publication would create, then what a person adds.
      const bind = async (column: string, output: string, matchJson = '{}', isActive = true): Promise<void> => {
        await ok(
          await editor.request.put(`${base}/bindings/${String(columns.get(column) ?? 0)}/${output}`, { data: { matchJson, isActive } }),
          `binding ${column}/${output}`,
        );
      };
      await bind('OUT_A', 'OUT_A');
      await bind('OUT_B', 'OUT_B');
      for (const output of extra) {
        for (let month = 1; month <= Months; month += 1) await bind(`C${two(month)}`, output);
      }
      await bind('C01', 'OUT_A', '{"KIND":"x"}');
      await bind('C02', 'OUT_B', '{}', false);
      everything = await ok<BindingPage>(await editor.request.get(`${base}/bindings/page?limit=500`), 'bindings');
    } finally {
      await editor.close();
    }
    const total = everything.totalCount;
    expect(total).toBeGreaterThan(100);

    // The stand administrator has no Calculation.EditRule, so the page is opened by the methodologist.
    await page.context().clearCookies();
    await signIn(page, Editor.userName, Editor.password);
    const lists: string[] = [];
    page.on('request', (request) => {
      if (/\/methodologies\/\d+\/bindings(\/page)?(\?|$)/.test(request.url())) lists.push(request.url());
    });
    await page.goto(`/admin/methodologies/${String(methodologyId)}/versions`);

    const section = page.locator('[data-section="bindings"]');
    await expect(section.getByTestId('binding-automatic')).toHaveText('Connected automatically: 1 table × 2 outputs', { timeout: 30_000 });
    const issue = (state: string) => section.locator(`[data-binding-issue="${state}"]`);
    await expect(issue('OutputWithoutColumn')).toContainText('OUT_NONE');
    await expect(issue('Condition')).toContainText('OUT_A');
    await expect(issue('SwitchedOff')).toContainText('OUT_B');
    await expect(issue('OtherName')).toHaveCount(1);
    expect(lists, 'the full list is not read until somebody opens it').toEqual([]);
    await section.scrollIntoViewIfNeeded();
    await fits(page, 1366);
    await testInfo.attach('summary-1366', { body: await page.screenshot({ fullPage: true }), contentType: 'image/png' });
    await fits(page, 1600);
    await testInfo.attach('summary-1600', { body: await page.screenshot({ fullPage: true }), contentType: 'image/png' });
    await page.setViewportSize({ width: 1366, height: 900 });

    const list = section.getByTestId('binding-list');
    const rows = list.locator('tbody tr');
    await issue('SwitchedOff').getByRole('button').click();
    await expect(rows).toHaveCount(1);
    await expect(rows.first()).toHaveAttribute('data-binding-state', 'SwitchedOff');
    await rows.first().getByRole('button').click();
    const dialog = page.getByRole('dialog');
    await expect(dialog.getByRole('textbox', { name: /output/i }).first()).toHaveValue('OUT_B');
    await expect(dialog.getByRole('checkbox')).not.toBeChecked();

    // Switched on again: the line leaves the summary, the binding is now one with another name.
    await dialog.getByRole('checkbox').check();
    await dialog.getByRole('button', { name: 'Save', exact: true }).click();
    await expect(dialog).toBeHidden();
    await expect(issue('SwitchedOff')).toHaveCount(0);

    await list.getByRole('button', { name: 'Show all bindings', exact: true }).click();
    await expect(rows).toHaveCount(100);
    const status = list.locator('[data-infinite-status]');
    await expect(status).toHaveText(`Showing 100 of ${String(total)}`);
    await status.scrollIntoViewIfNeeded();
    await expect(rows).toHaveCount(total);
    await fits(page, 1366);

    await list.getByRole('searchbox').fill('out_x03');
    await expect(rows).toHaveCount(Months);
    await expect(rows.first()).toContainText('No condition');
    await testInfo.attach('list-search', { body: await page.screenshot(), contentType: 'image/png' });
  });
});

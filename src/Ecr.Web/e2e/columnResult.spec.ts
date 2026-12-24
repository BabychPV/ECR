import { expect, test, type Page } from '@playwright/test';
import { arrange, createEditor, Editor, editorContext, ok, TableCalc } from './missingInputsFixture';

/**
 * fx-column-shows-result: in the form of a month column the author chooses which result of a methodology it shows, once for the whole
 * header group. The codes of the columns say nothing about the result; the publication connects them.
 *
 * Run (stand: `tools/e2e-stand.ps1`): `npx playwright test -g "Template column: shows result"`.
 */
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

async function signIn(page: Page, userName: string, password: string): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'the sign-in page was not drawn').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(userName);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

const monthColumn = (ordinal: number, header: string, monthNumber: number): Record<string, unknown> => ({
  headerL10n: { en: header },
  ordinal,
  dataType: 'Calculated',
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
  isMonthColumn: true,
  monthNumber,
});

test.describe('Template column: shows result', () => {
  test.describe.configure({ timeout: 300_000 });

  test('one choice for the months of a group, connected by the publication', async ({ page, browser }, testInfo) => {
    if (PeriodKey === '') throw new Error('no stand: ECR_E2E_PERIOD is not set (tools/e2e-stand.ps1)');
    await page.setViewportSize({ width: 1366, height: 900 });
    await signIn(page, 'e2e-admin', 'E2E-Adm1n-Work-2026!');
    await createEditor(page, browser);
    const editor = await editorContext(browser, Editor.password);
    let methodologyCode = '';
    try {
      methodologyCode = (await arrange(page, editor.request)).methodologyCode;
    } finally {
      await editor.close();
    }

    const templateCode = methodologyCode.replace('E2EMI_', 'E2EMi');
    const found = await ok<{ items: { id: number; code: string }[] }>(
      await page.request.get(`/api/v1/templates?limit=100&q=${templateCode}`),
      'template',
    );
    const templateId = found.items.find((item) => item.code === templateCode)?.id ?? 0;
    const versions = await ok<{ items: { id: number }[] }>(
      await page.request.get(`/api/v1/templates/${String(templateId)}/versions?limit=100`),
      'versions',
    );
    const draft = await ok<{ versionId: number }>(
      await page.request.post(`/api/v1/templates/${String(templateId)}/versions`, {
        data: { versionNumber: '2.0.0.0', cloneFromVersionId: versions.items[0]?.id },
      }),
      'draft',
    );

    // The draft with its months in columns; the codes KG_1..KG_3 have nothing in common with the result EMISSION.
    const base = `/api/v1/template-versions/${String(draft.versionId)}`;
    await ok(await page.request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'layout of the version');
    const table = await ok<{ id: number }>(
      await page.request.put(`${base}/sheets/S1/tables/${TableCalc}`, {
        data: { nameL10n: { en: 'Calculated table' }, ordinal: 0, layoutKind: 'MonthsInColumns', rowMode: 'Dynamic', maxDynamicRows: null },
      }),
      'layout of the table',
    );
    const url = `${base}/tables/${String(table.id)}`;
    await ok(await page.request.put(`${url}/columns/OUT`, { data: monthColumn(2, 'OUT', 12) }), 'column OUT');
    const ids: number[] = [];
    for (const [index, month] of ['January', 'February', 'March'].entries()) {
      const saved = await ok<{ id: number }>(
        await page.request.put(`${url}/columns/KG_${String(index + 1)}`, { data: monthColumn(10 + index, `Gas, ${month}`, index + 1) }),
        `column ${month}`,
      );
      ids.push(saved.id);
    }
    const groups = await ok<{ groups: { id: number; code: string }[] }>(
      await page.request.put(`${url}/header-groups`, {
        data: { groups: [{ code: 'GAS', parentCode: null, ordinal: 1, labelL10n: { en: 'Burned gas' } }] },
      }),
      'header group',
    );
    await ok(
      await page.request.patch(`${base}/presentation`, {
        data: ids.map((entityId) => ({
          entityType: 'ColumnDef',
          entityId,
          field: 'HeaderGroupId',
          value: String(groups.groups[0]?.id ?? 0),
        })),
      }),
      'columns of the group',
    );

    await page.goto(`/admin/templates/${String(templateId)}/versions/${String(draft.versionId)}?node=t:${String(table.id)}&tab=columns`);
    await page.getByRole('row').filter({ hasText: 'Gas, January' }).getByRole('button', { name: 'Edit', exact: true }).click();
    const dialog = page.getByRole('dialog');
    const field = dialog.getByRole('textbox', { name: 'Shows result' });
    await expect(field).toBeVisible({ timeout: 30_000 });
    const shots = async (name: string): Promise<void> => {
      for (const width of [1366, 1600]) {
        await page.setViewportSize({ width, height: 900 });
        await dialog.locator('[data-column-result]').scrollIntoViewIfNeeded();
        const over = await dialog.evaluate((node) => node.scrollWidth - node.clientWidth);
        expect(over, `sideways scroll of the dialog at ${String(width)} px`).toBeLessThanOrEqual(0);
        await testInfo.attach(`${name}-${String(width)}`, { body: await page.screenshot(), contentType: 'image/png' });
      }
    };
    const state = dialog.locator('[data-result-state]');
    await expect(state).toHaveAttribute('data-result-state', 'none');
    await shots('1-nothing-chosen');

    await field.fill('NOT_YET');
    await expect(state).toHaveAttribute('data-result-state', 'unknown');
    await shots('2-name-nobody-has');

    await field.fill('');
    await field.click();
    await expect(page.getByRole('option').filter({ hasText: 'EMISSION' })).toBeVisible();
    await shots('3-list-of-results');
    await field.click();
    await page.getByRole('option').filter({ hasText: 'EMISSION' }).click();
    await expect(state).toHaveAttribute('data-result-state', 'connects');
    await dialog.getByRole('button', { name: 'Set the same result for them' }).click();
    await shots('4-chosen-for-the-group');
    await dialog.getByRole('button', { name: 'Save column', exact: true }).click();
    await expect(dialog).toBeHidden({ timeout: 30_000 });

    const results = await ok<{ columns: { columnCode: string; result: string | null; isChosen: boolean }[] }>(
      await page.request.get(`${url}/results`),
      'results of the table',
    );
    expect(results.columns.filter((c) => c.columnCode.startsWith('KG_')).map((c) => [c.columnCode, c.result, c.isChosen])).toEqual([
      ['KG_1', 'EMISSION', true],
      ['KG_2', 'EMISSION', true],
      ['KG_3', 'EMISSION', true],
    ]);
    const plan = await ok<{ connectedColumns: number }>(await page.request.get(`${base}/publish-connections`), 'plan of the publication');
    expect(plan.connectedColumns).toBe(3);
  });
});

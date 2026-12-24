import { expect, test, type Page } from '@playwright/test';
import { arrange, createEditor, Editor, editorContext, ok, TableCalc } from './missingInputsFixture';

/**
 * fx-publish-connects-columns: publishing a template version connects its new result column to the methodology by itself. The dialog says
 * it before the press, the page shows afterwards what was done; the methodology is not published again.
 *
 * Run (stand: `tools/e2e-stand.ps1`): `npx playwright test -g "Template publication: result columns"`.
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

const resultColumn = (ordinal: number, header: string): Record<string, unknown> => ({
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
});

test.describe('Template publication: result columns', () => {
  test.describe.configure({ timeout: 300_000 });

  test('the dialog says what will be connected, the publication connects it', async ({ page, browser }, testInfo) => {
    if (PeriodKey === '') throw new Error('no stand: ECR_E2E_PERIOD is not set (tools/e2e-stand.ps1)');
    await page.setViewportSize({ width: 1366, height: 768 });
    await signIn(page, 'e2e-admin', 'E2E-Adm1n-Work-2026!');
    await createEditor(page, browser);
    const editor = await editorContext(browser, Editor.password);
    let methodologyCode = '';
    try {
      methodologyCode = (await arrange(page, editor.request)).methodologyCode;
    } finally {
      await editor.close();
    }

    // A new draft: the result column named like the output, and one no methodology has a result for.
    const templateCode = methodologyCode.replace('E2EMI_', 'E2EMi');
    const found = await ok<{ items: { id: number; code: string }[] }>(
      await page.request.get(`/api/v1/templates?limit=100&q=${templateCode}`),
      'template',
    );
    const templateId = found.items.find((item) => item.code === templateCode)?.id ?? 0;
    expect(templateId).toBeGreaterThan(0);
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
    const base = `/api/v1/template-versions/${String(draft.versionId)}`;
    const structure = await ok<{ sheets: { tables: { id: number; code: string }[] }[] }>(await page.request.get(`${base}/structure`), 'structure');
    const tableId = structure.sheets.flatMap((sheet) => sheet.tables).find((table) => table.code === TableCalc)?.id ?? 0;
    await ok(
      await page.request.put(`${base}/tables/${String(tableId)}/columns/EMISSION`, { data: resultColumn(10, 'Emission per month') }),
      'column with a result',
    );
    await ok(
      await page.request.put(`${base}/tables/${String(tableId)}/columns/SPARE`, { data: resultColumn(11, 'Reserve result') }),
      'column without a result',
    );

    await page.goto(`/admin/templates/${String(templateId)}/versions/${String(draft.versionId)}`);
    await page.getByTestId('version-publish').click();
    const dialog = page.getByRole('dialog');
    const before = dialog.locator('[data-template-connections="before"]');
    await expect(before.getByText('Will be connected to methodologies: 1')).toBeVisible({ timeout: 30_000 });
    await expect(before.locator('[data-reason="NoResult"]')).toContainText('Reserve result');
    await expect(before).not.toContainText('SPARE');
    for (const width of [1366, 1600]) {
      await page.setViewportSize({ width, height: width === 1366 ? 768 : 900 });
      const over = await dialog.evaluate((node) => node.scrollWidth - node.clientWidth);
      expect(over, `sideways scroll of the dialog at ${String(width)} px`).toBeLessThanOrEqual(0);
      await testInfo.attach(`dialog-${String(width)}`, { body: await page.screenshot(), contentType: 'image/png' });
    }

    await dialog.getByRole('textbox').fill('e2e: result columns');
    await dialog.getByRole('button', { name: 'Publish', exact: true }).click();
    const after = page.locator('[data-template-connections="after"]');
    await expect(after.getByText('Connected to methodologies: 1')).toBeVisible({ timeout: 60_000 });
    await expect(after.getByRole('link')).toHaveAttribute('href', '/admin/consistency');
    for (const width of [1366, 1600]) {
      await page.setViewportSize({ width, height: width === 1366 ? 768 : 900 });
      await testInfo.attach(`answer-${String(width)}`, { body: await page.screenshot(), contentType: 'image/png' });
    }

    // The methodology was published once: the binding of the new version is there, exactly like an automatic one.
    await page.context().clearCookies();
    await signIn(page, Editor.userName, Editor.password);
    const methodologies = await ok<{ items?: { id: number; code: string }[] } | { id: number; code: string }[]>(
      await page.request.get('/api/v1/methodologies?limit=500'),
      'methodologies',
    );
    const list = Array.isArray(methodologies) ? methodologies : (methodologies.items ?? []);
    const methodologyId = list.find((item) => item.code === methodologyCode)?.id ?? 0;
    const bindings = await ok<{ items: { state: string; templateVersion: string; binding: { columnCode: string; isActive: boolean } }[] }>(
      await page.request.get(`/api/v1/methodologies/${String(methodologyId)}/bindings/page?limit=100`),
      'bindings',
    );
    const own = bindings.items.filter((item) => item.templateVersion === '2.0.0.0' && item.binding.columnCode === 'EMISSION');
    expect(own.map((item) => [item.state, item.binding.isActive])).toEqual([['Automatic', true]]);
  });
});

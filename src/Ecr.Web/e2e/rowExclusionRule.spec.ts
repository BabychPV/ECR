import { expect, test, type APIResponse } from '@playwright/test';
import { signIn } from './multiSheet';

/**
 * ✎ R3 row-active-condition F2 (AC-1): конструктор шаблону → таблиця → «Rows excluded when»: колонка статусу (Lookup),
 * значення «рахується», «статус обовʼязковий» → Save → сервер (`GET …/structure`) бачить правило; після публікації
 * редактор лише для читання. Фікстура — через API (новий шаблон, чернетка, таблиця з колонкою-довідником).
 */
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);
  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

function column(ordinal: number, code: string, dataType: string, lookupRegistryDefId: number | null): Record<string, unknown> {
  return {
    headerL10n: { en: code }, ordinal, dataType, isRequired: false, isReadOnly: false, isHidden: false,
    precision: 18, scale: 4, defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId, styleId: null, unitId: null,
  };
}

test.describe('Правило таблиці «Rows excluded when» (R3 F2)', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  test('чернетка: колонка статусу + значення + «статус обовʼязковий» зберігаються; опублікована — лише читання', async ({ page }) => {
    test.setTimeout(240_000);
    await signIn(page);

    // Власний довідник статусів (не темпоральний) з двома записами — як `airScope.ts` (definition + batch).
    const code = `E2EST${String(Date.now()).slice(-8)}`;
    await ok(await page.request.post('/api/v1/registries', { data: { code, nameL10n: { en: 'E2E status' }, isTemporal: false } }), 'довідник');
    await ok(
      await page.request.put(`/api/v1/registries/${code}/definition`, {
        headers: { 'If-Match': '1' },
        data: {
          fields: [{ id: null, code: 'STATUS_CODE', nameL10n: { en: 'Code' }, dataType: 'String', ordinal: 1, isRequired: true, isKey: true, lookupRegistryDefId: null, unitId: null }],
          rules: [], reason: 'e2e fixture: row exclusion status',
        },
      }),
      'опис довідника',
    );
    const items = ['RUNNING', 'INACTIVE'].map((value) => ({
      clientRowId: value, op: 'upsert', id: null, code: value, baseVersion: null, values: { STATUS_CODE: value },
    }));
    await ok(await page.request.post(`/api/v1/registries/${code}/entries/batch?dryRun=false`, { data: { items } }), 'записи');
    const registry = await ok<{ id: number; code: string }>(await page.request.get(`/api/v1/registries/${code}/definition`), 'опис');
    const entries = await ok<{ id: number; display: string; code: string }[]>(await page.request.get(`/api/v1/registries/${code}/entries`), 'записи');
    const entry = entries.find((e) => e.code === 'RUNNING') ?? null;
    expect(entry, 'запис RUNNING').not.toBeNull();

    const stamp = String(Date.now());
    const template = await ok<{ templateId: number }>(
      await page.request.post('/api/v1/templates', { data: { code: `E2ERowEx${stamp}`, nameL10n: { en: `E2E row exclusion ${stamp}` } } }), 'шаблон');
    const version = await ok<{ versionId: number }>(
      await page.request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }), 'версія');
    const base = `/api/v1/template-versions/${String(version.versionId)}`;
    await ok(await page.request.put(`${base}/sheets/S1`, { data: { nameL10n: { en: 'Sheet 1' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'аркуш');
    const table = await ok<{ id: number }>(
      await page.request.put(`${base}/sheets/S1/tables/T1`, { data: { nameL10n: { en: 'Table 1' }, ordinal: 0, layoutKind: 'Static', rowMode: 'Dynamic', maxDynamicRows: 50 } }), 'таблиця');
    await ok(await page.request.put(`${base}/tables/${String(table.id)}/columns/STATUS`, { data: column(0, 'STATUS', 'Lookup', registry.id) }), 'колонка статусу');
    await ok(await page.request.put(`${base}/tables/${String(table.id)}/columns/VOLUME`, { data: column(1, 'VOLUME', 'Decimal', null) }), 'колонка даних');

    await page.goto(`/admin/templates/${String(template.templateId)}/versions/${String(version.versionId)}?node=t:${String(table.id)}`);
    const editor = page.getByTestId('row-exclusion-editor');
    await expect(editor).toBeVisible({ timeout: 60_000 });

    await editor.getByRole('textbox', { name: 'Status column' }).click();
    await page.getByRole('option', { name: 'STATUS', exact: true }).click();
    await editor.getByRole('textbox', { name: 'Row is counted when the status is' }).click();
    await page.getByRole('option', { name: entry!.display || entry!.code }).first().click();
    await page.keyboard.press('Escape');
    await editor.getByLabel('Status is required in a row with data (blocks submit)').check();
    await editor.getByRole('button', { name: 'Save rule' }).click();

    await expect.poll(async () => {
      const structure = await ok<{ sheets: { tables: { id: number; rowExclusion: { statusColumnCode: string; countedEntryIds: number[]; statusRequired: boolean } | null }[] }[] }>(
        await page.request.get(`${base}/structure`), 'структура');
      return structure.sheets[0]?.tables.find((t) => t.id === table.id)?.rowExclusion ?? null;
    }, { timeout: 30_000 }).toEqual(expect.objectContaining({ statusColumnCode: 'STATUS', countedEntryIds: [entry!.id], statusRequired: true }));

    // Після публікації — лише читання (зміна правила — новою версією, AC-4).
    await ok(await page.request.post(`${base}/publish`, { data: { reason: 'e2e: row exclusion' } }), 'публікація');
    await page.reload();
    await expect(page.getByTestId('row-exclusion-editor')).toBeVisible({ timeout: 60_000 });
    await expect(page.getByTestId('row-exclusion-editor').getByRole('button', { name: 'Save rule' })).toHaveCount(0);
  });
});

import { randomBytes } from 'node:crypto';
import { expect, test, type APIRequestContext, type APIResponse, type Page } from '@playwright/test';

/**
 * F158 on the real stand (workflow `e2e-stand`, `grep: registryValueReaders`): a changed value of an EXISTING record that a formula reads.
 * The person is told which template reads it before the save, may keep editing or save anyway; a value nobody reads is saved at once.
 *
 * Invented data only, made through the API: a registry with a name and a note, and a published template with `REGFIELD([PICK], 'NAME')`.
 * ⛔ Without the stand the file FAILS, it is not skipped.
 */
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

interface World {
  readonly registry: string;
  readonly template: string;
  readonly entryId: number;
}

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.ok(), `${what}: ${String(response.status())} ${body.slice(0, 1000)}`).toBe(true);

  return (body === '' ? null : JSON.parse(body)) as T;
}

const field = (code: string, name: string, ordinal: number, isKey: boolean): Record<string, unknown> => ({
  id: null, code, nameL10n: { values: { en: name } }, dataType: 'String', ordinal, isRequired: isKey, isKey, lookupRegistryDefId: null, unitId: null,
});

const column = (ordinal: number, header: string, dataType: string, lookupRegistryDefId: number | null): Record<string, unknown> => ({
  headerL10n: { en: header }, ordinal, dataType, isRequired: false, isReadOnly: false, isHidden: false, precision: null, scale: null,
  defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId, styleId: null, unitId: null,
});

async function arrange(request: APIRequestContext): Promise<World> {
  const stamp = `${Date.now().toString(36)}${randomBytes(2).toString('hex')}`.toUpperCase();
  const registry = `E2E_VR_${stamp}`;
  await ok(await request.post('/api/v1/registries', { data: { code: registry, nameL10n: { en: `E2E value readers ${stamp}` }, isTemporal: false } }), 'registry');
  const definition = await ok<{ id: number; definitionVersion: number; codeMode?: string | null }>(
    await request.get(`/api/v1/registries/${registry}/definition`), 'definition');
  await ok(await request.put(`/api/v1/registries/${registry}/definition`, {
    headers: { 'If-Match': `"${String(definition.definitionVersion)}"` },
    data: { fields: [field('KEY', 'Key', 1, true), field('NAME', 'Full name', 2, false), field('NOTE', 'Note', 3, false)], rules: [], reason: 'e2e: who reads a value' },
  }), 'fields');
  const entry = await ok<{ id: number }>(await request.post(`/api/v1/registries/${registry}/entries`, {
    data: {
      id: null, registryDefId: definition.id, code: definition.codeMode === 'Auto' ? '' : 'VR1', display: { values: { en: `Pump ${stamp}` } },
      parentEntryId: null, values: { KEY: `K-${stamp}`, NAME: 'North pump', NOTE: 'first note' },
    },
  }), 'record');

  const template = `E2EVR${stamp}`;
  const { templateId } = await ok<{ templateId: number }>(await request.post('/api/v1/templates', { data: { code: template, nameL10n: { en: `E2E reads a name ${stamp}` } } }), 'template');
  const { versionId } = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }), 'version');
  const base = `/api/v1/template-versions/${String(versionId)}`;
  await ok(await request.put(`${base}/sheets/S1`, { data: { nameL10n: { en: 'Pumps' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
  const table = await ok<{ id: number }>(
    await request.put(`${base}/sheets/S1/tables/T1`, { data: { nameL10n: { en: 'Work' }, ordinal: 0, layoutKind: 'Static', rowMode: 'Dynamic', maxDynamicRows: 5 } }), 'table');
  const tables = `${base}/tables/${String(table.id)}`;
  await ok(await request.put(`${tables}/columns/PICK`, { data: column(0, 'Pump', 'Lookup', definition.id) }), 'lookup');
  await ok(await request.put(`${tables}/columns/SHOWN`, { data: column(1, 'Name of the pump', 'Formula', null) }), 'formula column');
  const structure = await ok<{ sheets: { tables: { columns: { id: number; code: string }[] }[] }[] }>(await request.get(`${base}/structure`), 'structure');
  const shown = structure.sheets[0]?.tables[0]?.columns.find((item) => item.code === 'SHOWN')?.id ?? 0;
  await ok(await request.put(`${tables}/formulas/column/${String(shown)}`, { data: { dialect: 'Template', expression: "REGFIELD([PICK], 'NAME')" } }), 'formula');
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: who reads a value' } }), 'publish');

  return { registry, template, entryId: entry.id };
}

/** Saves of records the page has sent; the check without a save is not one. */
function savesOf(page: Page, registry: string): string[] {
  const sent: string[] = [];
  page.on('request', (request) => {
    const url = request.url();
    if (request.method() === 'POST' && url.includes(`/registries/${registry}/entries`) && !url.includes('dryRun=true')) sent.push(url);
  });

  return sent;
}

test.describe.configure({ timeout: 180_000 });

test.beforeEach(async ({ page }) => {
  await ok(await page.request.post('/api/v1/login/local', { data: Admin }), 'sign-in');
  await page.setViewportSize({ width: 1366, height: 900 });
});

test('registryValueReaders: the form of a record names the template that reads the changed value before it saves', async ({ page }, info) => {
  const world = await arrange(page.request);
  const sent = savesOf(page, world.registry);
  await page.goto(`/admin/registries/${world.registry}/entries?panel=entry-${String(world.entryId)}`);
  const drawer = page.locator(`[data-panel="entry-${String(world.entryId)}"]`).getByRole('dialog');
  await drawer.getByRole('button', { name: 'Edit', exact: true }).click({ timeout: 60_000 });
  const editor = page.getByRole('dialog', { name: 'Edit', exact: true });
  const name = editor.getByRole('textbox', { name: /^Full name/ });
  await expect(name).toHaveValue('North pump', { timeout: 30_000 });

  await name.fill('South pump');
  await editor.getByRole('button', { name: 'Save', exact: true }).click();
  const question = editor.locator('[data-value-readers="found"]');
  await expect(question).toContainText(world.template, { timeout: 30_000 });
  expect(sent, 'nothing is saved before the answer').toEqual([]);
  await page.screenshot({ path: info.outputPath('form-asks.png') });

  await question.getByRole('button', { name: 'Keep editing' }).click();
  await expect(question).toHaveCount(0);
  await expect(name).toHaveValue('South pump');
  expect(sent, '"Keep editing" saves nothing').toEqual([]);

  await editor.getByRole('button', { name: 'Save', exact: true }).click();
  await question.getByRole('button', { name: 'Save anyway' }).click({ timeout: 30_000 });
  await expect(editor).toHaveCount(0, { timeout: 30_000 });
  expect(sent).toHaveLength(1);
  await page.reload();
  await expect(drawer).toContainText('South pump', { timeout: 60_000 });
});

test('registryValueReaders: the table of records asks about a value that is read and saves the others at once', async ({ page }, info) => {
  const world = await arrange(page.request);
  const sent = savesOf(page, world.registry);
  await page.goto(`/admin/registries/${world.registry}/entries`);
  const cellOf = (text: string) => page.locator('[data-cell]').filter({ hasText: text });
  const change = async (from: string, to: string): Promise<void> => {
    await cellOf(from).focus();
    await page.keyboard.press('Enter');
    const input = page.locator('[data-cell] input');
    await expect(input).toBeFocused();
    await input.fill(to);
    await input.press('Enter');
    await expect(cellOf(to)).toBeVisible();
  };
  const save = page.getByRole('button', { name: 'Save 1 changes', exact: true });
  await expect(cellOf('North pump')).toBeVisible({ timeout: 60_000 });

  await change('first note', 'second note');
  await save.click();
  await expect.poll(() => sent.length, { message: 'nobody reads the note' }).toBe(1);
  await expect(page.locator('[data-value-readers]')).toHaveCount(0);
  await expect(save).toHaveCount(0, { timeout: 30_000 });

  await change('North pump', 'West pump');
  await save.click();
  const question = page.locator('[data-value-readers="found"]');
  await expect(question).toContainText(world.template, { timeout: 30_000 });
  expect(sent, 'nothing is saved before the answer').toHaveLength(1);
  await page.screenshot({ path: info.outputPath('table-asks.png') });
  await question.getByRole('button', { name: 'Save anyway' }).click();
  await expect.poll(() => sent.length).toBe(2);
  await expect(question).toHaveCount(0);

  await page.reload();
  await expect(cellOf('West pump')).toBeVisible({ timeout: 60_000 });
  await expect(cellOf('second note')).toBeVisible();
});

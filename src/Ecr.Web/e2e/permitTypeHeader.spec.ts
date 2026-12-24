import { expect, test, type Locator, type Page } from '@playwright/test';
import { axeViolations } from './axeRule';
import { CreatedPermitTypes } from './permitTypeCleanup';

/**
 * The permit header in the type editor, on a real stand: a field is added, a required role is taken away and the type is not
 * published, the role goes to the new field and the type is published, and in the next version the role moves with a warning.
 *
 * Only this proves that the editor, the contract and the database agree: the vitest tests stand on a mocked API.
 * Run: `npx playwright test permitTypeHeader` (stand - `tools/e2e-stand.ps1`).
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const EndRole = 'permit.actualEnd';
const NotOnForm = /The permit form doesn’t show this field yet/;

interface HeaderField {
  readonly code: string;
  readonly nameL10n: Record<string, string>;
  readonly systemRole: string | null;
}
interface TypeJson {
  readonly status: string;
  readonly version: number;
  readonly rowVersion: string;
  readonly nameL10n: Record<string, string>;
  readonly headerFields: readonly HeaderField[];
  readonly headerRoles: readonly { readonly code: string; readonly publishedField: string | null }[];
}

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'the sign-in page was not drawn').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

async function typeOf(page: Page, code: string): Promise<TypeJson> {
  const response = await page.request.get(`/api/v1/permit-types/${code}`);
  expect(response.ok(), `GET ${code}: ${response.status()}`).toBe(true);
  return (await response.json()) as TypeJson;
}

/** Code of the field that holds the role in the draft on the server. */
const holder = async (page: Page, code: string, role: string): Promise<string | null> =>
  (await typeOf(page, code)).headerFields.find((field) => field.systemRole === role)?.code ?? null;

const strip = (page: Page): Locator => page.getByRole('region', { name: 'What the system uses' });

async function openHeader(page: Page, code: string): Promise<void> {
  await page.goto(`/admin/permits/types/${code}?t=__head`);
  await expect(strip(page)).toBeVisible({ timeout: 30_000 });
}

/** Adds a Date field through the dialog; the dialog says where the field is not shown yet. */
async function addDateField(page: Page, name: string): Promise<void> {
  await page.getByRole('button', { name: 'Add field', exact: true }).click();
  const dialog = page.getByRole('dialog', { name: 'Add a field' });
  await expect(dialog.getByText(NotOnForm)).toBeVisible();
  await dialog.getByLabel('Name (English)').fill(name);
  await dialog.getByLabel('Type', { exact: true }).click();
  await page.getByRole('option', { name: 'Date', exact: true }).click();
  await dialog.getByRole('button', { name: 'Add field' }).click();
  await expect(dialog).toBeHidden();
}

async function publish(page: Page, code: string, reason: string, sentences: readonly RegExp[] = []): Promise<void> {
  await page.goto(`/admin/permits/types/${code}?dialog=publish-type`);
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByLabel('What changed')).toBeVisible({ timeout: 30_000 });
  for (const sentence of sentences) await expect(dialog.getByText(sentence)).toBeVisible();
  await dialog.getByLabel('What changed').fill(reason);
  const answer = page.waitForResponse((r) => r.request().method() === 'POST' && r.url().includes(`/permit-types/${code}/publish`), { timeout: 60_000 });
  await dialog.getByRole('button', { name: 'Publish' }).click();
  const response = await answer;
  expect(response.ok(), `publish: ${response.status()} ${response.ok() ? '' : (await response.text()).slice(0, 1000)}`).toBe(true);
}

test.describe('Header of a permit type in the editor', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: no stand. Stand: tools/e2e-stand.ps1.');

  const tracked = new CreatedPermitTypes();
  test.afterEach(async ({ page }) => {
    await tracked.cleanup(page);
  });

  test('a field is added, a required role is asked for before publishing, and a role moves in the next version', async ({ page }) => {
    test.setTimeout(240_000);
    await page.setViewportSize({ width: 1366, height: 900 });
    await signIn(page);

    const code = tracked.track(`E2E_HEAD_${Date.now()}`);
    const created = await page.request.post('/api/v1/permit-types', { data: { code, category: 'Water', nameL10n: { en: 'E2E header type' } } });
    expect(created.ok(), `create: ${await created.text()}`).toBe(true);
    const fresh = (await created.json()) as TypeJson;
    const oldEnd = fresh.headerFields.find((field) => field.systemRole === EndRole)?.code ?? '';
    expect(oldEnd).not.toBe('');
    // A type without a table is not published at all: the table comes from the API, the header is changed on the page.
    const column = {
      code: 'Name', nameL10n: { en: 'Name' }, dataType: 'String', unitId: null, required: true, key: true, group: null, precision: null,
      scale: null, listScope: null, listRegistryCode: null, siblingTableCode: null, choices: null, order: 1,
    };
    const table = { code: 'Points', nameL10n: { en: 'Points' }, order: 1, columns: [column], rules: [] };
    const put = await page.request.put(`/api/v1/permit-types/${code}`, {
      data: { category: 'Water', nameL10n: fresh.nameL10n, rowVersion: fresh.rowVersion, rules: [], tables: [table] },
    });
    expect(put.ok(), `replace: ${await put.text()}`).toBe(true);

    // 1. A new field without a role: saved, and the inspector says that the permit form does not show it.
    await openHeader(page, code);
    await addDateField(page, 'Closed on');
    const inspector = page.getByTestId('header-field-inspector');
    await expect(inspector.getByText(NotOnForm)).toBeVisible();
    await expect
      .poll(async () => (await typeOf(page, code)).headerFields.filter((f) => f.code === 'Closed_on').map((f) => f.systemRole ?? null), { timeout: 20_000 })
      .toEqual([null]);
    expect(await axeViolations(page, 'color-contrast', '[data-testid="header-field-inspector"]'), 'axe: inspector').toEqual([]);
    await test.info().attach('field-without-role', { body: await page.screenshot(), contentType: 'image/png' });

    // 2. The required role is taken away: the page offers nothing to publish and the server refuses, the type stays a draft.
    await strip(page).getByRole('button', { name: 'Edit what the system uses' }).click();
    await strip(page).getByRole('combobox', { name: /Actual end date/ }).selectOption('');
    await expect.poll(() => holder(page, code, EndRole), { timeout: 20_000 }).toBeNull();
    await page.goto(`/admin/permits/types/${code}?dialog=publish-type`);
    const dialog = page.getByRole('dialog');
    await expect(dialog.getByText('This version can’t be published')).toBeVisible({ timeout: 30_000 });
    await expect(dialog.getByText('No field has the role “Actual end date”. It is required.')).toBeVisible();
    await expect(dialog.getByRole('button', { name: 'Publish' })).toHaveCount(0);
    const refused = await page.request.post(`/api/v1/permit-types/${code}/publish`, {
      data: { reason: 'E2E without the end date role', rowVersion: (await typeOf(page, code)).rowVersion },
    });
    expect(refused.status()).toBe(422);
    expect(await refused.text()).toContain(EndRole);
    expect((await typeOf(page, code)).status).toBe('Draft');

    // 3. The new field gets the role, and the type is published with it.
    await openHeader(page, code);
    await strip(page).getByRole('combobox', { name: /Actual end date/ }).selectOption('Closed_on');
    await expect.poll(() => holder(page, code, EndRole), { timeout: 20_000 }).toBe('Closed_on');
    await publish(page, code, 'E2E first version of the header');
    const published = await typeOf(page, code);
    expect(published.status).toBe('Published');
    expect(published.headerRoles.find((role) => role.code === EndRole)?.publishedField).toBe('Closed_on');

    // 4. The next version: the role moves only after the warning, and the publish dialog repeats what changes.
    const next = await page.request.post(`/api/v1/permit-types/${code}/new-version`);
    expect(next.ok(), `new version: ${next.status()}`).toBe(true);
    await openHeader(page, code);
    await strip(page).getByRole('button', { name: 'Edit what the system uses' }).click();
    await strip(page).getByRole('combobox', { name: /Actual end date/ }).selectOption(oldEnd);
    const warning = strip(page).getByRole('alert');
    await expect(warning.getByText(/Role “Actual end date” moves from “Closed on”/)).toBeVisible();
    expect(await holder(page, code, EndRole)).toBe('Closed_on');
    await warning.getByRole('button', { name: 'Move role' }).click();
    await expect.poll(() => holder(page, code, EndRole), { timeout: 20_000 }).toBe(oldEnd);
    await publish(page, code, 'E2E the role goes back', [/Role “Actual end date” moves from “Closed on”/, /The validity period of the permits doesn’t change/]);
    const second = await typeOf(page, code);
    expect(second.headerRoles.find((role) => role.code === EndRole)?.publishedField).toBe(oldEnd);
    expect(second.headerFields.map((field) => field.code)).toContain('Closed_on');
  });
});

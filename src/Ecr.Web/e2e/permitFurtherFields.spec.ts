import { expect, test, type Page } from '@playwright/test';
import { axeViolations } from './axeRule';

/**
 * Header fields of a permit without a role, on a real stand: "New permit" asks for the required one, the permit form saves all
 * of them together with the header, and they are read back after a reload.
 *
 * Only this proves that the form, the contract and the database agree: the vitest tests stand on a mocked API.
 * Run: `npx playwright test permitFurtherFields` (stand - `tools/e2e-stand.ps1`). A published type can't be removed
 * (`ECR-PRM-4094`): its code is unique per run, the permit is removed.
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'the sign-in page was not drawn').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

/** Switches the theme in the user menu (the page isn't reloaded), so what was typed into the form stays. */
async function setScheme(page: Page, scheme: 'light' | 'dark'): Promise<void> {
  const html = page.locator('html');
  if ((await html.getAttribute('data-mantine-color-scheme')) !== scheme) {
    await page.getByRole('button', { name: new RegExp(Admin.user, 'i') }).first().click();
    await page.getByText(scheme === 'dark' ? 'Dark' : 'Light', { exact: true }).first().click();
    await page.keyboard.press('Escape');
  }
  await expect(html).toHaveAttribute('data-mantine-color-scheme', scheme, { timeout: 15_000 });
}

function column(code: string, name: string, dataType: string, over: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    code, nameL10n: { en: name }, dataType, unitId: null, required: false, key: false, group: null, precision: null, scale: null,
    listScope: null, listRegistryCode: null, siblingTableCode: null, choices: null, systemRole: null, order: 1, ...over,
  };
}

async function publishType(page: Page, code: string): Promise<void> {
  const created = await page.request.post('/api/v1/permit-types', { data: { code, category: 'Water', nameL10n: { en: code } } });
  expect(created.ok(), `create: ${await created.text()}`).toBe(true);
  const fresh = (await created.json()) as { rowVersion: string; nameL10n: Record<string, string>; headerFields: unknown[] };
  const put = await page.request.put(`/api/v1/permit-types/${code}`, {
    data: {
      category: 'Water', nameL10n: fresh.nameL10n, rowVersion: fresh.rowVersion, rules: [],
      tables: [{ code: 'Limits', nameL10n: { en: 'Limits' }, order: 1, columns: [column('Name', 'Name', 'String', { key: true, required: true })], rules: [] }],
      headerFields: [
        ...fresh.headerFields,
        column('Decision', 'Decision number', 'String', { required: true }),
        column('Rate', 'Agreed rate', 'Decimal'),
        column('Signed', 'Signed on', 'Date'),
        column('Paper', 'Paper copy', 'Bool'),
      ],
    },
  });
  expect(put.ok(), `replace: ${await put.text()}`).toBe(true);
  const { rowVersion } = (await put.json()) as { rowVersion: string };
  const published = await page.request.post(`/api/v1/permit-types/${code}/publish`, { data: { reason: 'E2E further fields', rowVersion } });
  expect(published.ok(), `publish: ${await published.text()}`).toBe(true);
}

test.describe('Permit header fields without a role', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: no stand. Stand: tools/e2e-stand.ps1.');

  let permitId: string | null = null;
  test.afterEach(async ({ page }) => {
    if (permitId !== null) expect((await page.request.delete(`/api/v1/permits/${permitId}`)).ok(), 'the draft was not removed').toBe(true);
    permitId = null;
  });

  test('asked for in "New permit", saved in the form, read back', async ({ page }) => {
    test.setTimeout(240_000);
    await page.setViewportSize({ width: 1366, height: 900 });
    await signIn(page);
    const code = `E2E_FF_${Date.now()}`;
    await publishType(page, code);

    // 1. The wizard asks only for the required field and doesn't go on without it.
    await page.goto('/admin/permits');
    await page.getByRole('button', { name: /^New permit$/ }).first().click();
    const wizard = page.getByRole('dialog', { name: /^New permit/ });
    await wizard.locator(`#permit-type-${code}`).check({ timeout: 30_000 });
    await wizard.getByTestId('wizard-next').click();
    await wizard.getByRole('textbox', { name: /^Permit number/ }).fill(`FF-${code}`);
    await expect(wizard.getByText('Optional fields you can fill in later, on the permit page: 3.')).toBeVisible();
    await expect(wizard.getByRole('textbox', { name: /^Agreed rate/ })).toHaveCount(0);
    await wizard.getByTestId('wizard-next').click();
    await expect(wizard.getByText('Fill in this field.')).toBeVisible();
    await wizard.getByRole('textbox', { name: /^Decision number/ }).fill('D-1');
    await wizard.getByTestId('wizard-next').click();
    await wizard.getByTestId('wizard-apply').click();
    await page.waitForURL(/\/admin\/permits\/\d+$/, { timeout: 30_000 });
    permitId = new URL(page.url()).pathname.split('/').pop() ?? null;

    // 2. The form: a wrong number is named under the field, then everything is saved at once.
    const group = page.getByRole('group', { name: 'Further details' });
    await expect(group.getByRole('textbox', { name: /^Decision number/ })).toHaveValue('D-1', { timeout: 30_000 });
    await group.getByRole('textbox', { name: /^Agreed rate/ }).fill('abc');
    await page.getByRole('button', { name: 'Save changes' }).click();
    await expect(group.getByText('Enter a number.')).toBeVisible();
    await expect(page.getByText('Nothing was saved. Correct the marked fields: 1.')).toBeVisible();
    for (const scheme of ['light', 'dark'] as const) {
      await setScheme(page, scheme);
      await expect(group.getByText('Enter a number.'), `${scheme}: the message left with the theme`).toBeVisible();
      for (const rule of ['color-contrast', 'label', 'aria-valid-attr-value']) {
        expect(await axeViolations(page, rule, 'main form'), `axe ${rule}, ${scheme}: header form`).toEqual([]);
      }
      await test.info().attach(`form-error-${scheme}`, { body: await page.screenshot({ fullPage: true }), contentType: 'image/png' });
    }
    await setScheme(page, 'light');
    await group.getByRole('textbox', { name: /^Agreed rate/ }).fill('0.1234567890123456');
    await group.getByRole('checkbox', { name: 'Paper copy' }).check();
    await page.getByRole('textbox', { name: /^Location/ }).fill('E2E facility');
    await page.getByRole('button', { name: 'Save changes' }).click();

    const stored = async (): Promise<unknown> => {
      const permit = (await (await page.request.get(`/api/v1/permits/${permitId ?? ''}`)).json()) as { location: string; fields: { code: string; value: string | null }[] };
      return [permit.location, ...permit.fields.map((field) => field.value)];
    };
    await expect.poll(stored, { timeout: 20_000 }).toEqual(['E2E facility', 'D-1', '0.1234567890123456', null, 'true']);

    // 3. After a reload the form shows what was saved.
    await page.reload();
    await expect(group.getByRole('checkbox', { name: 'Paper copy' })).toBeChecked({ timeout: 30_000 });
    await expect(group.getByRole('textbox', { name: /^Decision number/ })).toHaveValue('D-1');
    await test.info().attach('form-saved', { body: await page.screenshot({ fullPage: true }), contentType: 'image/png' });
  });
});

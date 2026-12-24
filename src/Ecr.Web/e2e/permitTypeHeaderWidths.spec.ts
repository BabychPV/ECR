import { expect, test, type APIResponse, type Locator, type Page } from '@playwright/test';
import { cutTexts, outsideWindow } from './headerLayout';
import { CreatedPermitTypes } from './permitTypeCleanup';

/**
 * The four approved states of the permit header editor (edit, a role that moves, an empty required role, the publish
 * dialog) on the real page with the real API, at 1366 and 1600 px: no text is cut, nothing leaves the window, the field
 * list and the inspector stand side by side. Also the line under "Type" with numbers counted by the database.
 *
 * Run: `npx playwright test permitTypeHeaderWidths` (stand - `tools/e2e-stand.ps1`). Pictures are attached to the report.
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const Widths = [1366, 1600] as const;
const EndRole = 'permit.actualEnd';

interface TypeJson {
  readonly rowVersion: string;
  readonly nameL10n: Record<string, string>;
  readonly headerFields: readonly { readonly code: string; readonly systemRole: string | null }[];
}

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  expect(response.ok(), `${what}: ${response.status()} ${response.ok() ? '' : (await response.text()).slice(0, 1000)}`).toBe(true);
  return (await response.json()) as T;
}

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'the sign-in page was not drawn').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

const strip = (page: Page): Locator => page.getByRole('region', { name: 'What the system uses' });
const inspector = (page: Page): Locator => page.getByTestId('header-field-inspector');
const holder = async (page: Page, code: string): Promise<string | null> =>
  (await ok<TypeJson>(await page.request.get(`/api/v1/permit-types/${code}`), 'type')).headerFields.find((field) => field.systemRole === EndRole)?.code ?? null;

async function openHeader(page: Page, code: string, query = ''): Promise<void> {
  await page.goto(`/admin/permits/types/${code}?t=__head${query}`);
  await expect(strip(page)).toBeVisible({ timeout: 30_000 });
}

/** The state that is on the screen now, at both widths. */
async function checkWidths(page: Page, state: string, scope: Locator): Promise<void> {
  for (const width of Widths) {
    await page.setViewportSize({ width, height: 900 });
    await page.evaluate(async () => {
      await document.fonts.ready;
      await Promise.allSettled(document.getAnimations().filter((a) => Number.isFinite(a.effect?.getComputedTiming().endTime)).map((a) => a.finished));
    });
    await test.info().attach(`permit-header-${state}-${width}`, { body: await page.screenshot(), contentType: 'image/png' });
    await expect.poll(() => cutTexts(scope), { message: `${state}, ${width} px: text is cut` }).toEqual([]);
    expect(await outsideWindow(page, scope), `${state}, ${width} px: outside the window`).toEqual([]);
  }
}

test.describe('Widths of the permit header editor', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: no stand. Stand: tools/e2e-stand.ps1.');

  const tracked = new CreatedPermitTypes();
  const permits: number[] = [];
  test.afterEach(async ({ page }) => {
    for (const id of permits.splice(0)) {
      const removed = await page.request.delete(`/api/v1/permits/${id}`);
      expect([204, 404], `permit ${id}: ${removed.status()}`).toContain(removed.status());
    }
    await tracked.cleanup(page);
  });

  test('edit, role, missing and publish fit at 1366 and 1600 px, and the counts under the type are the real ones', async ({ page }) => {
    test.setTimeout(240_000);
    await page.setViewportSize({ width: 1366, height: 900 });
    await signIn(page);

    // Version 1 with one more date field and two permits; only one permit has a location. Then a draft of version 2.
    const code = tracked.track(`E2E_WIDTH_${Date.now()}`);
    const type = `/api/v1/permit-types/${code}`;
    const fresh = await ok<TypeJson>(
      await page.request.post('/api/v1/permit-types', { data: { code, category: 'Water', nameL10n: { en: 'E2E header widths' } } }),
      'create',
    );
    const base = {
      dataType: 'String', unitId: null, required: false, key: false, group: null, precision: null, scale: null, listScope: null,
      listRegistryCode: null, siblingTableCode: null, choices: null, systemRole: null,
    };
    const table = {
      code: 'Points', nameL10n: { en: 'Points' }, order: 1, rules: [],
      columns: [{ ...base, code: 'Name', nameL10n: { en: 'Name' }, required: true, key: true, order: 1 }],
    };
    const saved = await ok<TypeJson>(
      await page.request.put(type, {
        data: {
          category: 'Water', nameL10n: fresh.nameL10n, rowVersion: fresh.rowVersion, rules: [], tables: [table],
          headerFields: [...fresh.headerFields, { ...base, code: 'Extended_until', nameL10n: { en: 'Extended until' }, dataType: 'Date', order: 20 }],
        },
      }),
      'replace',
    );
    await ok(await page.request.post(`${type}/publish`, { data: { reason: 'E2E widths', rowVersion: saved.rowVersion } }), 'publish');
    for (const [number, location] of [['E2E-W-1', 'Invented place'], ['E2E-W-2', null]] as const) {
      const permit = await ok<{ id: number }>(
        await page.request.post('/api/v1/permits', {
          data: { typeCode: code, number: `${number}-${Date.now()}`, location, issueDate: null, validFrom: '2026-01-01', validTo: '2026-12-31', reportingFlags: null },
        }),
        'permit',
      );
      permits.push(permit.id);
    }
    await ok(await page.request.post(`${type}/new-version`), 'new version');

    // 1. Edit: the strip is closed, a field is open in the inspector.
    await openHeader(page, code, '&panel=Location');
    await expect(inspector(page).getByText('1 of 2 permits has a value.')).toBeVisible();
    const editor = page.locator('.ph-editor');
    await checkWidths(page, 'edit', editor);
    const list = (await page.locator('.ph-main').boundingBox())!;
    const aside = (await inspector(page).boundingBox())!;
    expect(aside.x, 'the inspector stands beside the list').toBeGreaterThanOrEqual(list.x + list.width - 1);
    expect(list.width, 'the list is wider than the inspector').toBeGreaterThan(aside.width);
    await editor.getByRole('row', { name: 'Permit number' }).click();
    await expect(inspector(page).getByText('All 2 permits have a value.')).toBeVisible();
    await editor.getByRole('row', { name: 'Extended until' }).click();
    await expect(inspector(page).getByText('0 of 2 permits have a value.')).toBeVisible();

    // 2. Role: the end date moves, the warning is open.
    await openHeader(page, code);
    const before = await holder(page, code);
    await strip(page).getByRole('button', { name: 'Edit what the system uses' }).click();
    const end = strip(page).getByRole('combobox', { name: /Actual end date/ });
    await end.selectOption('Extended_until');
    await expect(strip(page).getByRole('alert')).toBeVisible();
    await checkWidths(page, 'role', editor);
    await strip(page).getByRole('button', { name: 'Move role' }).click();
    await expect.poll(() => holder(page, code), { timeout: 20_000 }).toBe('Extended_until');

    // 3. Publish: the dialog says what changes.
    await page.goto(`/admin/permits/types/${code}?t=__head&dialog=publish-type`);
    const dialog = page.getByRole('dialog');
    await expect(dialog.getByText(/^Role “Actual end date” moves/)).toBeVisible({ timeout: 30_000 });
    await checkWidths(page, 'publish', dialog);

    // 4. Missing: nobody holds the required role.
    await openHeader(page, code);
    // The strip is open by itself: a moved role asks for attention.
    await end.selectOption(before);
    await expect.poll(() => holder(page, code), { timeout: 20_000 }).toBe(before);
    await end.selectOption('');
    await strip(page).getByRole('button', { name: 'Move role' }).click();
    await expect.poll(() => holder(page, code), { timeout: 20_000 }).toBeNull();
    await expect(strip(page).getByText('Choose a field: this version can’t be published without it.')).toBeVisible();
    await checkWidths(page, 'missing', editor);
  });
});

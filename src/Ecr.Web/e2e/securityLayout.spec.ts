import { mkdirSync } from 'node:fs';
import { expect, test, type APIRequestContext, type Page } from '@playwright/test';

/**
 * fx-security-ux (human 07.12, live b50 screenshots): "Access · <user>" — «Sheets», «Periods from», «to» on ONE line,
 * the year-number hint does not move a field; Roles → custom role → "Edit permissions" — the checkbox does not cover the
 * first letter of the permission caption. Measured at 1366 and 1600 px; screenshots go to `SECURITY_UX_SHOTS`.
 * ⛔ Without a stand the file FAILS (`beforeAll`), it is not skipped (honesty-guard).
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const Role = `E2ESUX${Date.now().toString(36).toUpperCase().slice(-6)}`;
const Shots = process.env.SECURITY_UX_SHOTS ?? 'test-results/security-ux';
let roleId = 0;
let admin: APIRequestContext;

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first()).toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

test.describe('Security UX layout', () => {
  test.describe.configure({ mode: 'serial', timeout: 120_000 });

  test.beforeAll(async ({ playwright }, info) => {
    mkdirSync(Shots, { recursive: true });
    const baseURL = info.project.use.baseURL;
    admin = await playwright.request.newContext(baseURL === undefined ? {} : { baseURL });
    const login = await admin.post('/api/v1/login/local', { data: { userName: Admin.user, password: Admin.password } });
    expect(login.ok(), 'вхід адміна').toBe(true);
    const catalog = (await (await admin.get('/api/v1/permissions')).json()) as { code: string }[];
    const created = await admin.post('/api/v1/roles', {
      data: { code: Role, nameL10n: { en: `E2E layout ${Role}` }, permissionCodes: catalog.slice(0, 1).map((p) => p.code) },
    });
    expect(created.ok(), `роль: ${String(created.status())}`).toBe(true);
    const body = (await created.json()) as { roleId?: number; id?: number };
    roleId = body.roleId ?? body.id ?? 0;
  });

  test.afterAll(async () => {
    if (roleId !== 0) await admin.delete(`/api/v1/roles/${String(roleId)}`);
    await admin.dispose();
  });

  for (const width of [1366, 1600]) {
    test(`Security UX layout: Access dialog scope row ${String(width)}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await signIn(page);
      await page.goto('/admin/security?tab=users');
      await page.getByRole('button', { name: /^Access · e2e-admin$/ }).click();
      const dialog = page.getByRole('dialog');
      await expect(dialog.getByLabel(/^Periods from/)).toBeVisible({ timeout: 30_000 });
      const sheets = await dialog.locator('label', { hasText: /^Sheets/ }).first().boundingBox();
      const from = await dialog.locator('label', { hasText: /^Periods from/ }).first().boundingBox();
      const to = await dialog.locator('label', { hasText: /^to ·/ }).first().boundingBox();
      await page.screenshot({ path: `${Shots}/access-${String(width)}.png` });
      const box = await dialog.boundingBox();
      expect(sheets && from && to && box, 'поля й діалог відрендерені').toBeTruthy();
      if (sheets && from && to && box) {
        // one line: tops equal, to is to the right of from, nothing leaves the dialog
        expect(Math.abs(sheets.y - from.y), 'Sheets і Periods from — одна лінія').toBeLessThanOrEqual(1);
        expect(Math.abs(from.y - to.y), 'Periods from і to — одна лінія').toBeLessThanOrEqual(1);
        expect(to.x).toBeGreaterThan(from.x + from.width - 1);
        expect(to.x + to.width).toBeLessThanOrEqual(box.x + box.width + 1);
      }
    });

    test(`Security UX layout: role permissions edit checkbox ${String(width)}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await signIn(page);
      await page.goto(`/admin/security?role=${Role}`);
      await page.getByTestId('role-edit-permissions').click();
      const detail = page.getByTestId('role-detail');
      const heads = detail.locator('[data-permission-group] > button');
      for (let i = 0; i < Math.min(await heads.count(), 3); i += 1) {
        if ((await heads.nth(i).getAttribute('aria-expanded')) !== 'true') await heads.nth(i).click();
      }
      const rows = detail.locator('[data-editing="true"]');
      await expect(rows.first()).toBeVisible();
      await page.screenshot({ path: `${Shots}/role-edit-${String(width)}.png` });
      const n = Math.min(await rows.count(), 12);
      for (let i = 0; i < n; i += 1) {
        const row = rows.nth(i);
        const check = await row.locator('.mantine-Checkbox-root').boundingBox();
        const text = await row.locator('[data-two-line-primary]').boundingBox();
        expect(check && text, 'прапорець і підпис').toBeTruthy();
        if (check && text) expect(check.x + check.width, `рядок ${String(i)}: прапорець не накриває підпис`).toBeLessThanOrEqual(text.x + 0.5);
      }
    });
  }

  test('Security UX layout: Compare roles and Grants lists', async ({ page }) => {
    await page.setViewportSize({ width: 1366, height: 900 });
    await signIn(page);
    await page.goto('/admin/security?tab=grants');
    await page.waitForLoadState('networkidle');
    await page.screenshot({ path: `${Shots}/grants-1366.png` });
    await page.goto('/admin/security?view=compare');
    await page.waitForLoadState('networkidle');
    await page.screenshot({ path: `${Shots}/compare-1366.png` });
  });
});

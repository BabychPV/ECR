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
      // ✎ e2e-flake-securitylayout: ряд міряється тричі поспіль на свіжому відкритті діалогу — одиничний збіг не доказ.
      for (let run = 1; run <= 3; run += 1) {
        await page.goto('/admin/security?tab=users');
        await page.getByRole('button', { name: /^Access · e2e-admin$/ }).click();
        const dialog = page.getByRole('dialog');
        await expect(dialog.getByLabel(/^Periods from/)).toBeVisible({ timeout: 30_000 });
        await page.screenshot({ path: `${Shots}/access-${String(width)}.png` });
        // ✎ e2e-flake-securitylayout: усі прямокутники читаються В ОДНОМУ такті сторінки й повторюються, доки діалог не
        // осяде. Раніше чотири окремі `boundingBox()` (кожен — окремий round-trip) могли потрапити по різні боки зсуву
        // розкладки, коли діалог добирав вміст (ролі, проєкти) між вимірами: «to» «опускався» на 9,5 px відносно «from»
        // без жодного дефекту продукту (48006309246 flaky, 48019231116 червоний). Справжній дефект тримається стабільно
        // й падає й тут.
        const measure = async (): Promise<{ sheets: DOMRect; from: DOMRect; to: DOMRect; box: DOMRect } | null> =>
          dialog.evaluate((root) => {
            const rect = (re: RegExp): DOMRect | null => {
              const label = Array.from(root.querySelectorAll('label')).find((el) => re.test((el.textContent ?? '').trim()));

              return label === undefined ? null : label.getBoundingClientRect();
            };
            const sheets = rect(/^Sheets/);
            const from = rect(/^Periods from/);
            const to = rect(/^to ·/);

            return sheets && from && to ? { sheets, from, to, box: root.getBoundingClientRect() } : null;
          });
        await expect
          .poll(
            async () => {
              const m = await measure();
              if (m === null) return 'поля й діалог не відрендерені';
              if (Math.abs(m.sheets.y - m.from.y) > 1) return `Sheets і Periods from — одна лінія (Δ ${String(m.sheets.y - m.from.y)})`;
              if (Math.abs(m.from.y - m.to.y) > 1) return `Periods from і to — одна лінія (Δ ${String(m.from.y - m.to.y)})`;
              if (m.to.x <= m.from.x + m.from.width - 1) return 'to лівіше від кінця from';
              if (m.to.x + m.to.width > m.box.x + m.box.width + 1) return 'to виходить за діалог';

              return 'ok';
            },
            { timeout: 10_000, intervals: [100, 250, 500], message: 'ряд області дії не став в одну лінію' },
          )
          .toBe('ok');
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

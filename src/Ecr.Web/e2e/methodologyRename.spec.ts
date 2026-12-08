import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type Browser, type BrowserContext, type Page, type TestInfo } from '@playwright/test';

/**
 * ms-rename AC-0 — випадок людини (08.12): на сторінці Methodologies у рядку методології, чия назва дорівнює коду
 * (як ECW_C05_01), дія «More → Rename» → ввести назву → Enter → перелік показує «Назва (КОД)»; редактор версії
 * (заголовок сторінки скрипта) теж показує назву. Esc закриває діалог без запису; порожня назва повертає код.
 *
 * ⚠ Дані — свої: методологія `E2E_REN_<час>` (назва = код) і чернетка-скрипт, щоб відкрити редактор версії.
 * `afterAll` видаляє чернетку; порожній контейнер лишається на одноразовому стенді (як `methodologyUi.spec.ts`).
 * Знімки діалогу й переліку на 1366 і 1600 px — вкладеннями звіту і в `ECR_E2E_SHOTS_DIR`, якщо задано.
 *
 * Запуск (стенд — `tools/e2e-stand.ps1`): `npx playwright test -g "Methodology rename"`.
 */
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const ShotsDir = process.env['ECR_E2E_SHOTS_DIR'] ?? '';

interface Seed {
  readonly methodologyId: number;
  readonly versionId: number;
  readonly code: string;
}

let seed: Seed | null = null;

async function signedIn(browser: Browser): Promise<BrowserContext> {
  const context = await browser.newContext();
  const login = await context.request.post('/api/v1/login/local', { data: Admin });
  expect(login.ok(), `вхід: ${String(login.status())} ${await login.text()}`).toBe(true);
  return context;
}

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.userName);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

async function shot(page: Page, testInfo: TestInfo, name: string): Promise<void> {
  const body = await page.screenshot({ fullPage: false });
  await testInfo.attach(name, { body, contentType: 'image/png' });
  if (ShotsDir !== '') {
    mkdirSync(ShotsDir, { recursive: true });
    await page.screenshot({ path: path.join(ShotsDir, `${name}.png`) });
  }
}

async function openList(page: Page, code: string): Promise<ReturnType<Page['locator']>> {
  await page.goto(`/admin/methodologies?q=${encodeURIComponent(code)}`);
  const row = page.locator(`[data-methodology-row="${code}"]`);
  await expect(row).toBeVisible({ timeout: 30_000 });
  return row;
}

async function openRename(page: Page, row: ReturnType<Page['locator']>): Promise<ReturnType<Page['locator']>> {
  await row.locator('[data-methodology-more]').click();
  await page.getByRole('menuitem', { name: /^Rename$/ }).click();
  const dialog = page.getByRole('dialog', { name: 'Rename methodology' });
  await expect(dialog).toBeVisible();
  return dialog;
}

test.describe('Methodology rename: one name for all languages, shown as "Name (CODE)"', () => {
  test.describe.configure({ timeout: 180_000, mode: 'serial' });

  test.beforeAll(async ({ browser }) => {
    if (PeriodKey === '') throw new Error('стенда немає: в оточенні немає ECR_E2E_PERIOD (tools/e2e-stand.ps1)');

    const admin = await signedIn(browser);
    try {
      const code = `E2E_REN_${String(Date.now())}`;
      // ⚠ Назва = код — саме так виглядають перенесені методології ECW_* (у версій немає поля Name).
      const created = await admin.request.post('/api/v1/methodologies', {
        data: { code, group: null, kind: 'DataDriven', nameL10n: { en: code } },
      });
      expect(created.ok(), `методологія: ${await created.text()}`).toBe(true);
      const methodologyId = ((await created.json()) as { id: number }).id;

      const draft = await admin.request.post(`/api/v1/methodologies/${String(methodologyId)}/versions`, {
        data: { versionNumber: '1.0', copyFromVersionId: null, level: 'Configuration', engine: 'Script' },
      });
      expect(draft.ok(), `чернетка-скрипт: ${await draft.text()}`).toBe(true);
      const versionId = ((await draft.json()) as { id: number }).id;

      seed = { methodologyId, versionId, code };
    } finally {
      await admin.close();
    }
  });

  test.afterAll(async ({ browser }) => {
    if (seed === null) return;
    const admin = await signedIn(browser);
    try {
      await admin.request.delete(`/api/v1/methodologies/${String(seed.methodologyId)}/versions/${String(seed.versionId)}`);
    } finally {
      await admin.close();
    }
  });

  test('AC-0: Rename → Enter → list shows "Name (CODE)", version editor title shows the name; Esc cancels', async ({ page }, testInfo) => {
    const data = seed;
    if (data === null) throw new Error('немає сіду');
    const name = `Flare gas ${data.code.slice(-5)}`;

    await page.setViewportSize({ width: 1366, height: 768 });
    await signIn(page);

    // До перейменування: назва = код, код показано один раз.
    let row = await openList(page, data.code);
    await expect(row.locator('td').first()).toHaveText(data.code);

    // Esc — без запису.
    let dialog = await openRename(page, row);
    const input = dialog.getByLabel('Name');
    await expect(input).toBeFocused();
    await input.fill('Never saved');
    await page.keyboard.press('Escape');
    await expect(dialog).toBeHidden();
    await expect(row.locator('td').first()).toHaveText(data.code);

    // Rename → Enter.
    dialog = await openRename(page, row);
    await expect(dialog.getByLabel('Name')).toBeFocused();
    await dialog.getByLabel('Name').fill(name);
    await shot(page, testInfo, 'ms-rename-dialog-1366');
    await page.setViewportSize({ width: 1600, height: 900 });
    await shot(page, testInfo, 'ms-rename-dialog-1600');
    const saved = page.waitForResponse((r) => r.url().endsWith(`/api/v1/methodologies/${String(data.methodologyId)}/name`) && r.request().method() === 'PUT');
    await page.keyboard.press('Enter');
    expect((await saved).status()).toBe(200);
    await expect(dialog).toBeHidden();

    await expect(row.locator('td').first()).toHaveText(`${name} (${data.code})`);
    await shot(page, testInfo, 'ms-rename-list-1600');
    await page.setViewportSize({ width: 1366, height: 768 });
    await shot(page, testInfo, 'ms-rename-list-1366');

    // Одна назва для кожної мови: так зберіг сервер.
    const listed = await page.request.get('/api/v1/methodologies');
    const mine = ((await listed.json()) as { id: number; nameL10n: { values: Record<string, string> } }[])
      .find((m) => m.id === data.methodologyId);
    expect(mine?.nameL10n.values).toEqual({ en: name, ru: name, kz: name });

    // Редактор версії: заголовок — назва, а не код.
    await page.goto(`/admin/methodologies/${String(data.methodologyId)}/versions/${String(data.versionId)}/script`);
    await expect(page.getByRole('heading', { level: 1 })).toContainText(name, { timeout: 30_000 });

    // Порожня назва — назад до коду.
    row = await openList(page, data.code);
    dialog = await openRename(page, row);
    await dialog.getByLabel('Name').fill('');
    await dialog.getByRole('button', { name: 'Save' }).click();
    await expect(dialog).toBeHidden();
    await expect(row.locator('td').first()).toHaveText(data.code);
  });
});

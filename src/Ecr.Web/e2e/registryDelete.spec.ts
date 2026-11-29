import { expect, test, type APIResponse, type Page } from '@playwright/test';
import { axeViolations } from './axeRule';

/**
 * ✎ 29.11 (P-1129-REGDEL): безпечне видалення довідника через інтерфейс — архів → повернення → архів → видалення.
 * Довідник-жертва створюється тут же (`POST /api/v1/registries`, без полів і записів), тож нічого не використовує.
 *
 * Що доводиться тут, а не у vitest/xUnit: справжній сервер із правом `Registry.Delete` (`e2e-admin`), панель на
 * сторінці опису довідника, зникнення з переліку після архіву, навігація після видалення і контраст діалогу.
 *
 * Запуск (стенд — `tools/e2e-stand.ps1`): `npx playwright test registryDelete`.
 */
const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first()).toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Operator.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Operator.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  expect(response.ok(), `${what}: ${String(response.status())} ${await response.text()}`).toBe(true);
  const text = await response.text();
  return (text === '' ? null : JSON.parse(text)) as T;
}

async function listed(page: Page, code: string): Promise<boolean> {
  const list = await ok<{ code: string }[]>(await page.request.get('/api/v1/registries'), 'перелік довідників');
  return list.some((item) => item.code === code);
}

async function act(page: Page, button: RegExp, confirm: RegExp, reason: string, typedCode?: string): Promise<void> {
  await page.getByRole('button', { name: button }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog).toBeVisible();
  const go = dialog.getByRole('button', { name: confirm });
  await expect(go).toBeDisabled();
  await dialog.getByRole('textbox', { name: /Reason/i }).fill(reason);
  if (typedCode !== undefined) {
    await dialog.getByRole('textbox', { name: /Type the registry code/i }).fill(typedCode.toLowerCase());
    await expect(go).toBeDisabled();
    await dialog.getByRole('textbox', { name: /Type the registry code/i }).fill(typedCode);
  }
  await expect(go).toBeEnabled({ timeout: 30_000 });
  await go.click();
  await expect(dialog).toBeHidden({ timeout: 30_000 });
}

test.describe('Видалення довідника: архів → повернення → архів → видалення', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає. Стенд: tools/e2e-stand.ps1.');

  for (const scheme of ['light', 'dark'] as const) {
    test(`невикористаний довідник проходить два кроки · ${scheme}`, async ({ page }) => {
      await page.emulateMedia({ colorScheme: scheme });
      await page.setViewportSize({ width: 1280, height: 900 });
      await signIn(page);

      const code = `E2EREG${scheme.toUpperCase()}${String(Date.now()).slice(-6)}`;
      await ok(
        await page.request.post('/api/v1/registries', {
          data: { code, nameL10n: { en: `e2e ${code}` }, isTemporal: false },
        }),
        'новий довідник',
      );

      await page.goto(`/admin/registries/${code}/definition`);
      const panel = page.locator('[data-registry-deletion-panel]');
      await expect(panel).toBeVisible({ timeout: 30_000 });

      await act(page, /Archive registry/i, /^Archive$/i, 'e2e: archive');
      await expect(panel.locator('[data-registry-archived]')).toBeVisible({ timeout: 30_000 });
      expect(await listed(page, code), 'архівований лишився в переліку').toBe(false);

      await act(page, /^Restore$/i, /^Restore$/i, 'e2e: restore');
      await expect(panel.locator('[data-registry-archived]')).toHaveCount(0, { timeout: 30_000 });
      expect(await listed(page, code), 'повернутого немає в переліку').toBe(true);

      await act(page, /Archive registry/i, /^Archive$/i, 'e2e: archive again');
      await expect(panel.locator('[data-registry-archived]')).toBeVisible({ timeout: 30_000 });

      await page.getByRole('button', { name: /Delete permanently/i }).click();
      const dialog = page.getByRole('dialog');
      await expect(dialog.locator('[data-registry-delete-irreversible]')).toBeVisible();
      expect(await axeViolations(page, 'color-contrast', '[role="dialog"]')).toEqual([]);
      await page.screenshot({ path: `test-results/registry-delete-dialog-${scheme}.png` });
      await page.keyboard.press('Escape');
      await expect(dialog).toBeHidden();

      await act(page, /Delete permanently/i, /^Delete permanently$/i, 'e2e: delete', code);
      await page.waitForURL((url) => url.pathname === '/admin/registries', { timeout: 30_000 });
      expect((await page.request.get(`/api/v1/registries/${code}/definition`)).status(), 'довідник лишився').toBe(404);
    });
  }
});

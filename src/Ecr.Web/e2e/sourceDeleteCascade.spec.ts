import { mkdir } from 'node:fs/promises';
import path from 'node:path';
import { expect, test, type Page } from '@playwright/test';

/**
 * integ-source-delete-cascade (людина 17.12, квіз «Кошик 30 днів + блок»): видалення з'єднання з інтерфейсу — діалог
 * наслідків, підтвердження назвою й причиною, кошик на сторінці джерел і «Restore».
 *
 * З'єднання створюється через API (як у `sourceTestNotify.spec.ts`), щоб не залежати від сіду; після відновлення —
 * прибирається через діалог удруге (кошик стирає його задачею після утримання; код унікальний).
 *
 * Перевірки мовонезалежні: `data-delete-connection`, `data-source-delete-*`, `data-deleted-sources`,
 * `data-restore-source`. Знімки 1366×768: `test-results/source-delete-cascade/`.
 *
 * Запуск (стенд — `tools/e2e-stand.ps1`): `npx playwright test sourceDeleteCascade`.
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

const ShotDirectory = path.resolve('test-results', 'source-delete-cascade');

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

async function deleteThroughDialog(page: Page, code: string, shot?: string): Promise<void> {
  await page.goto(`/admin/sources?panel=${code}`);
  // F294: видалення — у меню «More actions».
  await page.locator('[data-connection-more]').click({ timeout: 30_000 });
  const button = page.locator('[data-delete-connection]');
  await expect(button, 'кнопка видалення на сторінці з\'єднання').toBeEnabled({ timeout: 30_000 });
  await button.click();

  const dialog = page.locator('[data-source-delete-dialog="DataSource"]');
  const submit = dialog.locator('[data-source-delete-submit]');
  await expect(submit, 'діалог наслідків відкрився').toBeVisible({ timeout: 30_000 });
  await expect(dialog.locator('[data-source-delete-allowed]'), 'порожнє з\'єднання нічого не блокує').toBeVisible();
  await expect(dialog.locator('[data-source-delete-group="entities"]')).toHaveAttribute('data-count', '0');

  // ⛔ Без причини й точної назви — вимкнено.
  await expect(submit).toBeDisabled();
  await dialog.locator('[data-source-delete-reason]').fill('e2e: retired connection');
  await dialog.locator('[data-source-delete-confirm]').fill(code.toLowerCase());
  await expect(submit, 'назва з іншим регістром не підтверджує').toBeDisabled();
  await dialog.locator('[data-source-delete-confirm]').fill(code);
  await expect(submit).toBeEnabled();

  if (shot !== undefined) {
    await page.screenshot({ path: path.join(ShotDirectory, shot) });
  }

  await submit.click();
  await expect(dialog, 'діалог закрився після 202').toBeHidden({ timeout: 30_000 });
}

test.describe('Sources: видалення з\'єднання — кошик і відновлення', () => {
  test.use({ viewport: { width: 1366, height: 768 } });

  test('видалити → кошик → Restore → з\'єднання знову в переліку', async ({ page }) => {
    test.slow();
    await mkdir(ShotDirectory, { recursive: true });
    await signIn(page);

    const code = `E2E_DEL_${Date.now()}`;
    const created = await page.request.post('/api/v1/data-sources', {
      data: {
        code,
        nameL10n: { en: 'E2E delete cascade' },
        transport: 'PiWebApi',
        endpoint: 'https://pi.e2e.invalid/piwebapi',
        catalog: 'E2E_AF',
        maxParallel: 4,
      },
    });
    expect(created.status(), `створення з'єднання: ${await created.text()}`).toBe(201);

    await deleteThroughDialog(page, code, 'dialog-1366.png');

    // Повернулись до переліку: з'єднання немає серед активних, є в кошику з «Restore».
    await expect(page.locator('[data-all-connections]')).toBeVisible({ timeout: 30_000 });
    await expect(page.locator(`[data-nav-connection="${code}"]`)).toHaveCount(0);
    await page.locator('[data-nav-trash]').click();
    const trashRow = page.locator(`[data-deleted-source="${code}"]`);
    await expect(trashRow, 'рядок у кошику').toBeVisible({ timeout: 30_000 });
    await trashRow.scrollIntoViewIfNeeded();
    await page.screenshot({ path: path.join(ShotDirectory, 'trash-1366.png') });

    await trashRow.locator(`[data-restore-source="${code}"]`).click();
    await expect(trashRow, 'відновлене зникло з кошика').toBeHidden({ timeout: 30_000 });

    // Відновлене з'єднання відкривається знову.
    await page.goto(`/admin/sources?panel=${code}`);
    await expect(page.locator(`[data-connection-page="${code}"]`), 'з\'єднання відновлено').toBeVisible({ timeout: 30_000 });

    // Прибирання — тим самим діалогом.
    await deleteThroughDialog(page, code);
  });
});

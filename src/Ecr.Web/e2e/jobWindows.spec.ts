import { expect, test, type Page } from '@playwright/test';

/**
 * ✎ integ-job-windows-screen (AC-3, AC-4): вкладка «Schedules» екрана задач на живому стенді — перелік задач від сервера,
 * зміна часу з переглядом і причиною діє одразу (перелік показує нове значення і джерело «цей екран»), картка
 * `calcpurge` на Health веде на вкладку. Знімки 1366/1600 — у вихідних даних тесту.
 *
 * Запуск (стенд — `tools/e2e-stand.ps1`): `npx playwright test jobWindows`.
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

/** Новий час, відмінний від чинного (щоб «Save» не був вимкнений як «без змін»). */
function another(current: string): string {
  return current === '05:10' ? '05:20' : '05:10';
}

test.describe('Jobs → Schedules: час фонових задач (integ-job-windows-screen)', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає. Стенд: tools/e2e-stand.ps1.');

  test('перелік від сервера, зміна з причиною діє одразу; Health веде на вкладку', async ({ page }) => {
    test.setTimeout(180_000);
    await signIn(page);

    // AC-4: картка calcpurge → вкладка розкладів.
    await page.goto('/admin/health');
    const link = page.locator('[data-health-section="calcpurge"] [data-health-job-windows-link]');
    await expect(link).toBeVisible({ timeout: 30_000 });
    await link.click();
    await page.waitForURL((url) => url.pathname === '/admin/jobs' && url.searchParams.get('tab') === 'windows');

    // AC-3: таблиця задач — від сервера (кількість рядків = кількість задач у відповіді).
    const list = page.waitForResponse((r) => r.url().endsWith('/api/v1/settings/job-windows') && r.request().method() === 'GET');
    await page.reload();
    const body = (await (await list).json()) as {
      items: { code: string; value: string }[];
      deploymentWindows: { windows: string[]; value: string; source: string };
    };
    expect(body.items.length).toBeGreaterThanOrEqual(3);
    // ✎ огляд #1307: вікна викладки — дані з сервера (екран → appsettings `Jobs:DeploymentWindows`), не код.
    await expect(page.locator(`[data-deployment-windows-source="${body.deploymentWindows.source}"]`)).toBeVisible();
    if (body.deploymentWindows.windows.length > 0) {
      await expect(page.locator('[data-deployment-windows-value]')).toHaveText(body.deploymentWindows.value);
    }
    await expect(page.locator('[data-deployment-windows-change]')).toBeVisible();
    for (const item of body.items) {
      await expect(page.locator(`[data-job-window-value="${item.code}"]`)).toHaveText(item.value);
    }

    for (const width of [1366, 1600]) {
      await page.setViewportSize({ width, height: 900 });
      await page.screenshot({ path: test.info().outputPath(`job-windows-${String(width)}.png`), fullPage: true });
    }

    // Зміна часу перевірки узгодженості: перегляд, причина, збереження — нове значення одразу в переліку.
    const code = 'consistency-check';
    const current = body.items.find((item) => item.code === code)?.value ?? '02:15';
    const next = another(current);
    await page.locator(`[data-job-window-change="${code}"]`).click();
    const dialog = page.locator(`[data-job-window-dialog="${code}"]`);
    await expect(dialog).toBeVisible();
    await dialog.locator('[data-job-window-input]').fill(next);
    await expect(dialog.locator('[data-job-window-preview]')).toBeVisible({ timeout: 15_000 });
    await dialog.locator('[data-job-window-reason]').fill('e2e: job windows screen');
    await page.screenshot({ path: test.info().outputPath('job-windows-dialog-1600.png') });

    const saved = page.waitForResponse((r) => r.url().includes(`/api/v1/settings/job-windows/${code}`) && r.request().method() === 'PUT');
    await dialog.locator('[data-dialog-primary]').click();
    expect((await saved).status()).toBe(200);
    await expect(page.locator(`[data-job-window-value="${code}"]`)).toHaveText(next, { timeout: 15_000 });
    const row = page.locator('tr', { has: page.locator(`[data-job-window-value="${code}"]`) });
    await expect(row.locator('[data-job-window-source="System"]')).toBeVisible();
  });
});

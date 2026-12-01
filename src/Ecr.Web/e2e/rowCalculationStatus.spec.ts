import { expect, test, type Page } from '@playwright/test';

/**
 * ✎ R3 row-active-condition F2 (AC-8): Info tab of the document inspector — «Row calculation»: status, counted by / not
 * counted by. The endpoint is REAL (the stand must answer 200 for the row shown in the grid); whether the stand has a run
 * with a partly counted row depends on its data, so only the body is replaced — path, rights, grid, inspector and catalogue
 * texts stay real. What the run stores is proved by CalculationRowStatusStoreTests and NoMatchingRuleDiagnosticTests.
 */
const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const DocumentId = process.env['ECR_E2E_DOCUMENT'] ?? '';

test.describe('інспектор рядка: статус розрахунку', () => {
  test.skip(
    PeriodKey === '' || DocumentId === '',
    'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.',
  );

  test('інспектор: Info показує, ким рядок враховано і ким ні', async ({ page }) => {
    test.slow();
    let realStatus = 0;
    let realBody: { countedBy?: unknown; notCountedBy?: unknown } = {};
    await page.route('**/api/v1/documents/*/calculation-row-status?**', async (route) => {
      const response = await route.fetch();
      realStatus = response.status();
      realBody = (await response.json()) as typeof realBody;
      await route.fulfill({
        response,
        json: {
          status: 'Partly',
          statusLabel: 'Partly',
          countedBy: [{ methodologyId: 1, code: 'E2E_COUNTED', reason: null }],
          notCountedBy: [{ methodologyId: 2, code: 'E2E_EXCLUDED', reason: 'inactive' }],
        },
      });
    });

    await signIn(page);
    await page.goto(`/documents/${DocumentId}?periodKey=${PeriodKey}&panel=info`);
    const grid = page.locator('revo-grid').first();
    await expect(grid).toBeVisible({ timeout: 60_000 });
    await grid.locator('revogr-viewport-scroll.rgCol revogr-data[type="rgRow"] .rgCell').first().click();

    const section = page.locator('[data-inspector-row-calc="Partly"]');
    await expect(section).toBeVisible({ timeout: 30_000 });
    expect(realStatus).toBe(200);
    expect(Array.isArray(realBody.countedBy)).toBe(true);
    expect(Array.isArray(realBody.notCountedBy)).toBe(true);
    await expect(section).toContainText('Counted by');
    await expect(section).toContainText('E2E_COUNTED');
    await expect(section).toContainText('E2E_EXCLUDED (status inactive)');
  });
});
async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first()).toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Operator.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Operator.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

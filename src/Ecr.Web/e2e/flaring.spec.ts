import { execFileSync } from 'node:child_process';
import path from 'node:path';
import { expect, test, type Page } from '@playwright/test';

/**
 * Екран «Факели» — з ✎ integ-calc-pi-4 це вкладка «Періоди й рядки» екрана «Зовнішні розрахунки» (старий адрес — редирект) (✎ integ-flert-ui, L3 DESIGN-pi-composition-methodology §5) на живому стенді: пункт бічного меню, перелік
 * суб'єктів, шторка з періодами, погоджений період незмінний (дії вимкнені, позначка «склад змінено після погодження»),
 * результати відкритого періоду, «Погодити» з підтвердженням і вивантаження «Flaring» у Excel. Знімки — 1366 і 1600 px.
 *
 * Дані — вигадані (правило власника 10.12): суб'єкт, періоди, прогони й результати кладе `tools/e2e/flaring-seed.sql` через
 * `sqlcmd` у тимчасову базу стенда (`ECR_E2E_SQL_*` виставляє `tools/e2e-stand.ps1`): API суб'єктів лише читає, рахує й
 * погоджує, а створює їх адміністратор (`flert-provision`). Тестових ендпоінтів у продукті немає.
 *
 * Права — роль `E2EAdmin`: `Calculation.View`, `Calculation.Recalculate`, `Document.ApproveAny`.
 *
 * Запуск: `npx playwright test flaring.spec.ts` (стенд — `tools/e2e-stand.ps1 -Grep flaring`).
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

/** Кладе вигаданий суб'єкт і його періоди (`tools/e2e/flaring-seed.sql`); код суб'єкта — `E2E_FLARE_<tag>`. */
function seed(tag: string, staleOpen = false): void {
  const server = process.env['ECR_E2E_SQL_SERVER'] ?? '';
  const database = process.env['ECR_E2E_SQL_DATABASE'] ?? '';
  const login = process.env['ECR_E2E_SQL_LOGIN'] ?? '';
  expect(server, 'ECR_E2E_SQL_SERVER (tools/e2e-stand.ps1)').not.toBe('');
  expect(database, 'ECR_E2E_SQL_DATABASE (tools/e2e-stand.ps1)').not.toBe('');
  expect(tag).toMatch(/^[A-Za-z0-9]+$/);

  const script = path.resolve(process.cwd(), '..', '..', 'tools', 'e2e', 'flaring-seed.sql');
  const args = ['-S', server, ...(login === '' ? ['-E'] : ['-U', login]), '-C', '-b', '-d', database, '-i', script, '-v', `Tag=${tag}`];
  try {
    execFileSync('sqlcmd', args, { encoding: 'utf8', stdio: 'pipe' });
    if (staleOpen) {
      // ✎ fx-low-followups-1312: додаток — відкритий період 202611 зі зміненим складом.
      const extra = path.resolve(process.cwd(), '..', '..', 'tools', 'e2e', 'flaring-seed-stale-open.sql');
      execFileSync('sqlcmd', args.map((a) => (a === script ? extra : a)), { encoding: 'utf8', stdio: 'pipe' });
    }
  } catch (error) {
    const failure = error as { stdout?: string; stderr?: string };
    throw new Error(`sqlcmd (flaring-seed ${tag}): ${failure.stdout ?? ''} ${failure.stderr ?? ''}`);
  }
}

test('Факели: перелік, погоджений період незмінний, результати, «Погодити», вивантаження', async ({ page }) => {
  test.setTimeout(180_000);
  const tag = Date.now().toString(36).toUpperCase();
  seed(tag);
  const code = `E2E_FLARE_${tag}`;

  await page.setViewportSize({ width: 1366, height: 860 });
  await signIn(page);

  // Пункт бічного меню (група Configure) веде на екран.
  await page.getByRole('link', { name: 'External calculations' }).first().click();
  await expect(page).toHaveURL(/\/admin\/external-calculations/);
  await expect(page.getByRole('heading', { name: 'External calculations', level: 1 })).toBeVisible({ timeout: 30_000 });

  // Пошук — параметр адреси `q` (FilterBar): той самий фільтр, що й поле пошуку.
  await page.goto(`/admin/flaring?q=${tag}`);
  const open = page.locator(`[data-subject-open="${code}"]`);
  await expect(open).toBeVisible({ timeout: 15_000 });
  await open.click();
  await page.getByRole('tab', { name: 'Periods and rows' }).click();

  // Погоджений період: дії вимкнені, позначка «склад змінено після погодження».
  await expect(page.getByTestId('flaring-recalc-202609')).toBeDisabled({ timeout: 15_000 });
  await expect(page.getByTestId('flaring-approve-202609')).toBeDisabled();
  await expect(page.getByTestId('flaring-composition-changed')).toHaveText('Composition changed after approval');
  // Відкритий період зі свіжим штампом: дії ввімкнені, позначки немає.
  await expect(page.getByTestId('flaring-recalc-202610')).toBeEnabled();
  await expect(page.getByTestId('flaring-approve-202610')).toBeEnabled();

  // Результати відкритого періоду.
  await page.getByRole('row', { name: /October 2026/ }).click();
  await expect(page.getByRole('heading', { name: 'Results for October 2026' })).toBeVisible();
  await expect(page.getByRole('cell', { name: 'F-1', exact: true }).first()).toBeVisible();
  await expect(page.getByTestId('extcalc-rows').locator('[data-output]').first()).toContainText('kg');

  await page.screenshot({ path: test.info().outputPath('flaring-1366.png'), fullPage: true });
  await page.setViewportSize({ width: 1600, height: 900 });
  await page.screenshot({ path: test.info().outputPath('flaring-1600.png'), fullPage: true });

  // Вивантаження «Flaring» суб'єкта за період — книга xlsx з кодом у назві.
  const download = page.waitForEvent('download');
  await page.getByTestId('flaring-export-subject').click();
  expect((await download).suggestedFilename()).toBe(`flaring-202610-${code}.xlsx`);

  // «Погодити» → підтвердження → період погоджений, дії вимкнені.
  await page.getByTestId('flaring-approve-202610').click();
  const confirm = page.getByRole('dialog', { name: /Approve October 2026/ });
  await confirm.getByRole('button', { name: 'Approve', exact: true }).click();
  await expect(page.getByTestId('flaring-approve-202610')).toBeDisabled({ timeout: 15_000 });
  await expect(page.getByTestId('flaring-recalc-202610')).toBeDisabled();
});

/**
 * ✎ fx-low-followups-1312 (AC-2, огляд L #1100): відкритий період зі зміненим складом — позначка «склад змінено», погодити не можна
 * (спершу перерахувати), «Перерахувати» доступне. Нові ЧИСЛА після перерахунку на e2e-стенді недосяжні (джерело
 * суб'єкта вигадане й недоступне) — їх доводить SQL-тест `Зміна_складу_перераховує_відкритий_період_сама__погоджений_не_чіпає`.
 */
test('Факели: відкритий період зі зміненим складом — позначка, «Погодити» вимкнено, «Перерахувати» доступне', async ({ page }) => {
  test.setTimeout(120_000);
  const tag = Date.now().toString(36).toUpperCase();
  seed(tag, true);
  const code = `E2E_FLARE_${tag}`;

  await page.setViewportSize({ width: 1366, height: 860 });
  await signIn(page);
  await page.goto(`/admin/flaring?q=${tag}`);
  await page.locator(`[data-subject-open="${code}"]`).click();
  await page.getByRole('tab', { name: 'Periods and rows' }).click();

  const row = page.getByRole('row', { name: /November 2026/ });
  await expect(row.getByTestId('flaring-composition-changed')).toBeVisible({ timeout: 15_000 });
  await expect(page.getByTestId('flaring-approve-202611')).toBeDisabled();
  await expect(page.getByTestId('flaring-recalc-202611')).toBeEnabled();
});

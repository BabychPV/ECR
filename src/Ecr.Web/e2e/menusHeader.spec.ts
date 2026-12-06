import { expect, test, type Page } from '@playwright/test';
import { axeViolations } from './axeRule';

/**
 * ✎ P-1206-FULL-UI-PASS, картка integ-fx-ui-menus-header (G3/G4/G5): випадки тестера на справжньому стенді.
 *   — C-06/A-09: відкритий список (Select ролі) і меню (More) закриваються прокруткою головного вікна, а не пливуть над шапкою;
 *   — C-07: у Select ролі «фільтр + Enter» вибирає єдиний збіг, Esc прибирає набраний текст; у списку — назви, а не коди;
 *   — C-14: смуга вкладок Security не стрибає, коли під назвою інше пояснення;
 *   — B-14: заголовок відкритого довідника — його назва;
 *   — A-17/C-13: фільтри переліку документів і мова в меню користувача — не рідні `<select>`;
 *   — G5: кнопки «Access» у рядках мають власні імена.
 * `ECR_SHOTS_DIR` — тека знімків 1366/1600 (без неї знімків немає, перевірки ті самі). Перевірки поведінки — `expect.soft`,
 * щоб на старій збірці знімки «до» лягли всі, а не до першого червоного кроку.
 */
const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const ShotsDir = process.env['ECR_SHOTS_DIR'] ?? '';
const Widths = [1366, 1600] as const;

test.describe('Меню, списки й шапка сторінки (integ-fx-ui-menus-header)', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  test('Select ролі: прокрутка закриває список, Enter вибирає єдиний збіг, Esc прибирає пошук', async ({ page }) => {
    await signIn(page);

    for (const width of Widths) {
      await page.setViewportSize({ width, height: 768 });
      await page.goto('/admin/security?tab=users');

      const role = page.getByRole('textbox', { name: /^(Role|Роль|Рөл)$/ });
      await expect(role, 'поле ролі не з\'явилось').toBeVisible({ timeout: 30_000 });
      await role.scrollIntoViewIfNeeded();
      await role.click();

      const list = page.getByRole('listbox').filter({ has: page.getByRole('option') }).first();
      await expect(list).toBeVisible();
      // Назви, а не коди: вбудована роль «DataEntry» у списку — «Data entry».
      await expect.soft(list.getByRole('option', { name: /^(Data entry|DataEntry)$/ })).toHaveText(/Data entry/);
      await shot(page, 'c06-role-open', width);

      await page.mouse.move(40, 400);
      await page.mouse.wheel(0, 300);
      await shot(page, 'c06-role-after-wheel', width);
      await expect.soft(list, 'список лишився відкритим після прокрутки сторінки').toBeHidden();
      await page.keyboard.press('Escape');
    }

    const role = page.getByRole('textbox', { name: /^(Role|Роль|Рөл)$/ });
    await role.click();
    await role.fill('Audit');
    await role.press('Enter');
    await expect.soft(role, 'Enter не вибрав єдиний збіг').toHaveValue(/^Auditor$/);

    await role.click();
    await role.fill('zzz');
    await role.press('Escape');
    await expect.soft(role, 'Esc лишив набраний текст').not.toHaveValue('zzz');

    // G5: «Access» у кожному рядку — з іменем людини, а не однакове «Access».
    await expect.soft(page.getByRole('button', { name: /^Access · / }).first()).toBeVisible();
    expect.soft(await axeViolations(page, 'button-name', 'main')).toEqual([]);
  });

  test('меню More закривається прокруткою, заголовок довідника — назва', async ({ page }) => {
    await signIn(page);
    const response = await page.request.get('/api/v1/registries');
    const registries = (await response.json()) as { code: string; nameL10n?: { values?: Record<string, string> | null } | null }[];
    const [registry] = registries;
    test.skip(registry === undefined, 'на стенді немає довідників');
    if (registry === undefined) return;
    const name = registry.nameL10n?.values?.['en'] ?? registry.code;

    for (const width of Widths) {
      await page.setViewportSize({ width, height: 768 });
      await page.goto(`/admin/registries?code=${encodeURIComponent(registry.code)}`);

      const heading = page.getByRole('heading', { level: 1 });
      await expect(heading).toBeVisible({ timeout: 30_000 });
      await page.waitForLoadState('networkidle');
      await expect.soft(heading, 'заголовок не показує назву довідника').toHaveText(name);
      await shot(page, 'b14-registry-heading', width);

      await page.getByRole('button', { name: /^(More actions|More|Ещё|Тағы)/ }).first().click();
      const menu = page.getByRole('menu');
      await expect(menu).toBeVisible();
      await shot(page, 'a09-more-open', width);
      await page.mouse.move(40, 500);
      await page.mouse.wheel(0, 300);
      await shot(page, 'a09-more-after-wheel', width);
      await expect.soft(menu, 'меню лишилось відкритим після прокрутки сторінки').toBeHidden();
      await page.keyboard.press('Escape');
    }
  });

  test('вкладки Security: смуга вкладок на тому самому місці на кожній вкладці', async ({ page }) => {
    await signIn(page);

    for (const width of Widths) {
      await page.setViewportSize({ width, height: 900 });
      const tops: number[] = [];

      for (const tab of ['roles', 'grants', 'users']) {
        await page.goto(`/admin/security?tab=${tab}`);
        const tabs = page.getByRole('tablist').first();
        await expect(tabs).toBeVisible({ timeout: 30_000 });
        await page.waitForLoadState('networkidle');
        tops.push(Math.round((await tabs.boundingBox())?.y ?? -1));
        await shot(page, `c14-security-${tab}`, width);
      }

      expect.soft(new Set(tops).size, `смуга вкладок стрибає: ${tops.join(', ')} (ширина ${String(width)})`).toBe(1);
    }
  });

  test('фільтри переліку документів і мова в меню — не рідні select', async ({ page }) => {
    await signIn(page);

    for (const width of Widths) {
      await page.setViewportSize({ width, height: 900 });
      await page.goto(`/?periodKey=${PeriodKey}`);
      await expect(page.locator('[data-document-filters]')).toBeVisible({ timeout: 30_000 });
      await page.waitForLoadState('networkidle');
      await shot(page, 'a17-documents-filters', width);
      expect.soft(await page.locator('main select').count(), 'у фільтрах переліку лишився рідний select').toBe(0);

      await page.locator('header').getByRole('button', { name: /e2e-admin/i }).first().click();
      const menu = page.getByRole('menu');
      await expect(menu).toBeVisible();
      await shot(page, 'c13-user-menu', width);
      expect.soft(await menu.locator('select').count(), 'мова в меню — рідний select').toBe(0);
      await page.keyboard.press('Escape');
    }
  });
});

async function shot(page: Page, name: string, width: number): Promise<void> {
  if (ShotsDir === '') return;
  await page.waitForTimeout(250);
  await page.screenshot({ path: `${ShotsDir}/${name}-${String(width)}.png` });
}

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Operator.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Operator.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

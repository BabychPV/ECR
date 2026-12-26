import { expect, test, type Browser, type BrowserContext, type Page } from '@playwright/test';
import { animationsFinished } from './axeRule';

/**
 * ✎ D-595 (звітні набори) проти РЕАЛЬНОГО сервера стенда (`tools/e2e-stand.ps1`, workflow `e2e-stand`,
 * `-Grep reportDatasetsLive`): екран `/admin/report-datasets` і редактор набору.
 *
 *  - перелік: кнопка створення відкриває діалог з клавіатури, Escape закриває його й повертає фокус на кнопку;
 *  - створення порожнього набору → редактор з позначкою «не опубліковано»;
 *  - зміна назви → «незбережені зміни» → збереження чернетки → після перезавантаження назва та сама;
 *  - перевірка порожнього набору: картка результату каже, що публікувати не можна;
 *  - доступність (axe, wcag2a/aa) діалогу створення і редактора у світлій і темній темі;
 *  - тексти ru і kz на екрані редактора;
 *  - у переліку рядок набору зі станом «чернетка».
 *
 * ⛔ Без стенда файл ПАДАЄ (`beforeAll`), а не пропускається (honesty-guard, `globalSetup.ts`).
 *
 * ⚠ Публікація й джерела тут НЕ перевіряються: в'юхи шаблонів стенда створює фоновий воркер, і сценарій від них не
 * залежить. Публікацію тримають тести API (`ReportDatasetsApiTests`) і тести бази.
 * ⚠ Набір лишається у базі стенда чернеткою: видалення наборів у продукті немає; код унікальний на прогін.
 * ⚠ Роль `E2EAdmin` стенда має `ReportDataset.View`/`Edit`/`Publish` (`tools/e2e-stand.ps1`).
 */
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const Suffix = String(Date.now() % 10_000_000);
const Code = `E2eRds${Suffix}`;
const FirstName = `E2E dataset ${Suffix}`;
const SecondName = `E2E dataset ${Suffix} renamed`;

async function signedIn(browser: Browser): Promise<BrowserContext> {
  const context = await browser.newContext({ viewport: { width: 1440, height: 900 } });
  const login = await context.request.post('/api/v1/login/local', {
    data: { userName: Admin.userName, password: Admin.password },
  });
  expect(login.ok(), `вхід ${Admin.userName}: ${String(login.status())} ${await login.text()}`).toBe(true);

  return context;
}

async function preference(page: Page, key: 'theme' | 'language', value: string | null): Promise<void> {
  const response =
    value === null
      ? await page.request.delete(`/api/v1/me/preferences/${key}`)
      : await page.request.put(`/api/v1/me/preferences/${key}`, {
          headers: { 'Content-Type': 'application/json' },
          data: JSON.stringify(value),
        });
  expect([200, 204, 404], `налаштування ${key}: ${String(response.status())}`).toContain(response.status());
}

async function axe(page: Page, scopeSelector: string): Promise<string[]> {
  // F168: the page fades in; a contrast read in the middle of it is not the contrast a person sees.
  await animationsFinished(page);
  await page.addScriptTag({ path: 'node_modules/axe-core/axe.min.js' });

  return page.evaluate(async (selector) => {
    const run = (window as unknown as {
      axe: { run: (c: Element, o: object) => Promise<{ violations: { id: string; nodes: { target: unknown[] }[] }[] }> };
    }).axe;
    const scope = document.querySelector(selector) ?? document.body;
    const result = await run.run(scope, { runOnly: { type: 'tag', values: ['wcag2a', 'wcag2aa'] } });

    return result.violations.flatMap((v) => v.nodes.map((n) => `${v.id}: ${String(n.target.join(' '))}`));
  }, scopeSelector);
}

test.describe('reportDatasets: перелік і редактор набору на реальному стенді (D-595)', () => {
  test.beforeAll(() => {
    if (PeriodKey === '') {
      throw new Error('стенда немає: в оточенні немає ECR_E2E_PERIOD (tools/e2e-stand.ps1)');
    }
  });

  test.describe.configure({ mode: 'serial', timeout: 240_000 });

  test('створення з клавіатури, збереження чернетки, перевірка, axe light/dark, тексти ru/kz, рядок у переліку', async ({ browser }) => {
    const admin = await signedIn(browser);
    const page = await admin.newPage();

    try {
      await preference(page, 'theme', 'light');
      await preference(page, 'language', 'en');

      // ── 1. Перелік: діалог створення з клавіатури ───────────────────────────────────
      await page.goto('/admin/report-datasets');
      await expect(page.getByRole('heading', { name: 'Report datasets', exact: true }).first()).toBeVisible({ timeout: 60_000 });

      const createButton = page.getByRole('button', { name: 'Create dataset' });
      await createButton.focus();
      await page.keyboard.press('Enter');
      const dialog = page.getByRole('dialog', { name: 'New report dataset' });
      await expect(dialog).toBeVisible();

      await page.keyboard.press('Escape');
      await expect(dialog).toBeHidden();
      await expect(createButton, 'після Escape фокус повертається на кнопку створення').toBeFocused();

      await page.keyboard.press('Enter');
      await expect(dialog).toBeVisible();

      // ── 2. Порожній набір: код і назва ──────────────────────────────────────────────
      await dialog.getByText('Empty', { exact: true }).click();
      await dialog.getByRole('textbox', { name: /^Code/ }).fill(Code);
      await dialog.getByRole('textbox', { name: /^Name · / }).first().fill(FirstName);
      expect(await axe(page, '[role="dialog"]'), 'axe: діалог створення, світла тема').toEqual([]);

      await dialog.getByRole('button', { name: 'Create', exact: true }).click();
      await page.waitForURL(/\/admin\/report-datasets\/\d+/, { timeout: 60_000 });
      const editorUrl = page.url();

      // ── 3. Редактор: стан, зміна назви, збереження ──────────────────────────────────
      await expect(page.getByText('Not published', { exact: true }).first()).toBeVisible({ timeout: 60_000 });
      const name = page.getByRole('textbox', { name: /^Name · / }).first();
      await expect(name).toHaveValue(FirstName);
      expect(await axe(page, 'body'), 'axe: редактор, світла тема').toEqual([]);

      await name.fill(SecondName);
      await expect(page.getByText('Unsaved changes', { exact: true }).first()).toBeVisible();

      const saved = page.waitForResponse(
        (response) => response.request().method() === 'PUT' && /\/api\/v1\/report-datasets\/\d+\/draft$/.test(new URL(response.url()).pathname),
        { timeout: 60_000 },
      );
      await page.getByRole('button', { name: 'Save draft' }).click();
      expect((await saved).status(), 'збереження чернетки').toBe(200);
      await expect(page.getByText('Unsaved changes', { exact: true })).toHaveCount(0);

      await page.reload();
      await expect(page.getByRole('textbox', { name: /^Name · / }).first()).toHaveValue(SecondName, { timeout: 60_000 });

      // ── 4. Перевірка: порожній набір публікувати не можна ───────────────────────────
      await page.getByRole('button', { name: 'Check', exact: true }).click();
      const check = page.locator('[data-dataset-check]');
      await expect(check).toBeVisible({ timeout: 60_000 });
      await expect(check).toContainText('Cannot be published');
      expect(await axe(page, 'body'), 'axe: редактор з результатом перевірки, світла тема').toEqual([]);

      // ── 5. Темна тема ───────────────────────────────────────────────────────────────
      await preference(page, 'theme', 'dark');
      await page.reload();
      await expect(page.getByRole('button', { name: 'Save draft' })).toBeVisible({ timeout: 60_000 });
      await page.getByRole('button', { name: 'Check', exact: true }).click();
      await expect(page.locator('[data-dataset-check]')).toBeVisible({ timeout: 60_000 });
      expect(await axe(page, 'body'), 'axe: редактор, темна тема').toEqual([]);
      await preference(page, 'theme', 'light');

      // ── 6. Тексти ru і kz ───────────────────────────────────────────────────────────
      for (const [language, save, checkLabel, notPublished] of [
        ['ru', 'Сохранить черновик', 'Проверить', 'Не опубликован'],
        ['kz', 'Жобаны сақтау', 'Тексеру', 'Жарияланбаған'],
      ] as const) {
        await preference(page, 'language', language);
        await page.goto(editorUrl);
        await expect(page.getByRole('button', { name: save }), `кнопка збереження, ${language}`).toBeVisible({ timeout: 60_000 });
        await expect(page.getByRole('button', { name: checkLabel, exact: true }), `кнопка перевірки, ${language}`).toBeVisible();
        await expect(page.getByText(notPublished, { exact: true }).first(), `позначка стану, ${language}`).toBeVisible();
      }
      await preference(page, 'language', 'en');

      // ── 7. Перелік: рядок набору зі станом «чернетка» ───────────────────────────────
      // Пошук переліку шукає й за назвами; рядок показує саме назву, а не код.
      await page.goto(`/admin/report-datasets?q=${encodeURIComponent(SecondName)}`);
      const row = page.locator('[data-list-table]').getByRole('row').filter({ hasText: `ds_${Code}` });
      await expect(row, 'пошук за новою назвою не знаходить рядок набору').toBeVisible({ timeout: 60_000 });
      await expect(row, 'рядок переліку показує назву набору').toContainText(SecondName);
      await expect(row).toContainText('Draft');
    } finally {
      await preference(page, 'theme', 'light');
      await preference(page, 'language', null);
      await admin.close();
    }
  });
});

import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type Page } from '@playwright/test';

/**
 * PI-FLOW-A (`D-597`, AC-0 / AC-5): випадки колеги людини 09.12 на `PI_AIR` — у справжньому браузері.
 *
 * Каталог джерела підмінено записаною формою відповіді PI SQL Client (`ECR_01_Air`: шаблон `PermitMetaDataArea`,
 * елемент `0001`, атрибути `Name_En`/`Region`, шаблон подій `HSE_401_Air`) — живого PI на стенді немає; решта
 * (вхід, шухляда з'єднання, вкладка Entities, тексти з каталогу рядків) — справжній сервер стенда.
 *
 * Перевіряє: корінь — шаблони, атрибут підписано `шаблон › елемент › атрибут`; після «Choose» «Chosen» видно БЕЗ
 * прокрутки (у вікні 1366×768 і 1600×900) і показує атрибут, а не `0001`; пошук іде на сервер; заголовки вкладки
 * Entities — «What in PI / Registry it writes to / State / If the element disappears in PI». Знімки — у
 * `ECR_E2E_REPORT_DIR` (якщо задано) і в `test-results`.
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const EntityId = Number(process.env['ECR_E2E_PI_EVENTS_ENTITY'] ?? '0');
const Connection = 'E2E_PI_EF';
const ReportDir = process.env['ECR_E2E_REPORT_DIR'] ?? '';

const Root = [
  { code: 'PermitMetaDataArea', displayName: 'PermitMetaDataArea', path: '?template=PermitMetaDataArea', kind: 'ElementTemplate', dataType: null, unitSymbol: null },
  { code: 'HSE_401_Air', displayName: 'HSE_401_Air', path: null, kind: 'EventTemplate', dataType: null, unitSymbol: null },
];
const Template = [
  { code: '?truncated', displayName: '17', path: null, kind: 'Truncated', dataType: null, unitSymbol: null },
  { code: 'PermitMetaDataArea|Name_En', displayName: 'PermitMetaDataArea › Name_En', path: null, kind: 'TemplateAttribute', dataType: 'String', unitSymbol: null },
  { code: 'PermitMetaDataArea|Region', displayName: 'PermitMetaDataArea › Region', path: null, kind: 'TemplateAttribute', dataType: 'String', unitSymbol: null },
  ...Array.from({ length: 15 }, (_, i) => {
    const name = String(i + 1).padStart(4, '0');
    return { code: name, displayName: `PermitMetaDataArea › ${name}`, path: name, kind: 'Element', dataType: 'Element', unitSymbol: null };
  }),
];
const View = { code: 'PermitMetaDataArea_V', displayName: 'PermitMetaDataArea_V', path: null, kind: 'TemplateView', dataType: null, unitSymbol: null };
const Element = ['Name_En', 'Name_Ru', 'On_Offshore', 'Region'].map((attribute) => ({
  code: `0001|${attribute}`,
  displayName: `PermitMetaDataArea › 0001 › ${attribute}`,
  path: `0001|${attribute}`,
  kind: 'Attribute',
  dataType: 'String',
  unitSymbol: null,
}));

test.describe('piFlowCatalog: каталог PI — шаблон › елемент › атрибут, «Chosen» угорі', () => {
  test.skip(EntityId === 0, 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  for (const viewport of [
    { width: 1366, height: 768 },
    { width: 1600, height: 900 },
  ]) {
    test(`piFlowCatalog: вибір атрибута з власником, «Chosen» без прокрутки — ${String(viewport.width)} px`, async ({ page }) => {
      test.slow();
      await page.setViewportSize(viewport);
      const searches: string[] = [];
      await page.route(/\/api\/v1\/data-sources\/\d+\/catalog/, async (route) => {
        const url = new URL(route.request().url());
        const at = url.searchParams.get('path') ?? '';
        const search = url.searchParams.get('search') ?? '';
        searches.push(search);
        const level = at === '' ? Root : at.startsWith('?template=') ? Template : Element;
        const items = level.filter((item) => item.displayName.toLowerCase().includes(search.toLowerCase()));
        await route.fulfill({ json: { items, nextCursor: null } });
      });

      await signIn(page);
      await page.goto(`/admin/sources?panel=${Connection}`);
      await page.getByRole('tab', { name: 'Entities' }).click({ timeout: 30_000 });

      const tab = page.locator(`[data-entities-tab="${Connection}"]`);
      await expect(tab).toBeVisible({ timeout: 30_000 });
      for (const header of ['What in PI', 'Registry it writes to', 'State', 'If the element disappears in PI']) {
        await expect(tab.getByRole('columnheader', { name: header })).toBeVisible();
      }
      await shot(page, `entities-${String(viewport.width)}`);

      await tab.locator('[data-add-entity-open]').click();
      const dialog = page.getByRole('dialog').filter({ has: page.locator('[data-add-entity-save]') });
      await expect(dialog.locator('[data-catalog-item="PermitMetaDataArea"]')).toHaveAttribute('data-catalog-kind', 'ElementTemplate');
      await dialog.locator('[data-catalog-item="PermitMetaDataArea"]').getByRole('button', { name: 'Open' }).click();
      // Атрибут шаблону без сутності-шаблону в з'єднанні: «Choose» немає, є примітка «спершу додайте шаблон».
      const templateAttribute = dialog.locator('[data-catalog-item="PermitMetaDataArea|Name_En"]');
      await expect(templateAttribute.locator('[data-catalog-not-choosable][data-catalog-needs-template]')).toBeVisible();
      await expect(templateAttribute.getByRole('button', { name: 'Choose' })).toHaveCount(0);
      // Маркер «показано перші N» — рядок без кнопок.
      await expect(dialog.locator('[data-catalog-truncated]')).toBeVisible();
      await expect(dialog.locator('[data-catalog-truncated] button')).toHaveCount(0);

      // Пошук — на сервер, у межах відкритого рівня.
      await dialog.getByRole('textbox', { name: 'Search in this level' }).fill('0001');
      await expect.poll(() => searches.includes('0001')).toBe(true);
      await expect(dialog.locator('[data-catalog-item="0002"]')).toHaveCount(0);
      await dialog.locator('[data-catalog-item="0001"]').getByRole('button', { name: 'Open' }).click();

      const attribute = dialog.locator('[data-catalog-item="0001|Name_En"]');
      await expect(attribute).toContainText('PermitMetaDataArea › 0001 › Name_En');
      await attribute.getByRole('button', { name: 'Choose' }).click();

      // ⛔ AC-0: вибране видно без прокрутки — у видимій частині вікна, з атрибутом і шляхом.
      const chosen = dialog.locator('[data-entity-chosen="0001|Name_En"]');
      await expect(chosen).toContainText('PermitMetaDataArea › 0001 › Name_En');
      await expect(chosen).toBeInViewport();
      await expect(dialog.locator('[data-add-entity-save]')).toBeEnabled();
      await shot(page, `add-entity-${String(viewport.width)}`);

      // Без горизонтального скролу сторінки.
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);

      // Нічого не заводимо на стенді: інші spec бачать з'єднання з однією сутністю подій.
      await dialog.getByRole('button', { name: 'Cancel' }).click();
      // Шухляда з'єднання — теж role=dialog; закрито має бути саме вікно додавання.
      await expect(page.locator('[data-add-entity-save]')).toHaveCount(0);
    });
  }

  test('piFlowCatalog: вʼюху можна завести з атрибутом ключа (PI-FLOW-C2, AC-7/AC-8)', async ({ page }) => {
    test.slow();
    await page.setViewportSize({ width: 1366, height: 768 });
    await page.route(/\/api\/v1\/data-sources\/\d+\/catalog/, async (route) => {
      await route.fulfill({ json: { items: [...Root, View], nextCursor: null } });
    });
    // POST перехоплено: стенд не міняється (інші spec бачать з'єднання з однією сутністю подій), тіло — доказ.
    const posted: Record<string, unknown>[] = [];
    await page.route(/\/api\/v1\/sources$/, async (route) => {
      if (route.request().method() !== 'POST') return route.fallback();
      posted.push(route.request().postDataJSON() as Record<string, unknown>);
      await route.fulfill({ status: 201, json: { id: 999_001, code: View.code, kind: 'TemplateView', keyAttribute: 'IssueId' } });
    });

    await signIn(page);
    await page.goto(`/admin/sources?panel=${Connection}`);
    await page.getByRole('tab', { name: 'Entities' }).click({ timeout: 30_000 });
    await page.locator(`[data-entities-tab="${Connection}"] [data-add-entity-open]`).click();
    const dialog = page.getByRole('dialog').filter({ has: page.locator('[data-add-entity-save]') });

    const view = dialog.locator(`[data-catalog-item="${View.code}"]`);
    await expect(view).toHaveAttribute('data-catalog-kind', 'TemplateView');
    await view.getByRole('button', { name: 'Choose' }).click();
    const key = dialog.getByRole('textbox', { name: 'Key attribute' });
    await expect(key).toBeVisible();
    await key.fill(' IssueId ');
    await shot(page, 'add-view-key-1366');
    await dialog.locator('[data-add-entity-save]').click();

    await expect.poll(() => posted.length).toBe(1);
    expect(posted[0]).toMatchObject({ code: View.code, kind: 'TemplateView', keyAttribute: 'IssueId' });
  });
});

async function shot(page: Page, name: string): Promise<void> {
  const file = `piflow-${name}.png`;
  await page.screenshot({ path: test.info().outputPath(file) });
  if (ReportDir !== '') {
    mkdirSync(ReportDir, { recursive: true });
    await page.screenshot({ path: path.join(ReportDir, file) });
  }
}

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first()).toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

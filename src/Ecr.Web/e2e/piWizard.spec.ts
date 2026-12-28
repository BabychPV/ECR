import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type Page } from '@playwright/test';

/**
 * integ-pi-wizard-6 (макет 11.12, екрани 1–6): майстер «Add PI data», картки з'єднань і сторінка сутності — у
 * справжньому браузері, на справжньому сервері стенда з його каталогом текстів.
 *
 * Живого PI на стенді немає: каталог, колонки й попередній перегляд вʼюхи підмінено записаною формою відповіді
 * PI SQL Client; з'єднання стенда `E2E_PI_EF` (PI Web API) у переліку з'єднань показано як PI SQL Client — майстер
 * доступний лише йому. Нічого не зберігається: майстер закривається «Cancel».
 *
 * Знімки 1366 і 1600 px — у `test-results` і, якщо задано, у `ECR_E2E_REPORT_DIR`.
 * Запуск (стенд — `tools/e2e-stand.ps1`): `npx playwright test piWizard`.
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const EntityId = Number(process.env['ECR_E2E_PI_EVENTS_ENTITY'] ?? '0');
const Connection = 'E2E_PI_EF';
const ReportDir = process.env['ECR_E2E_REPORT_DIR'] ?? '';

const View = 'FlareEvents_V';
const Root = [
  {
    code: View,
    displayName: View,
    path: null,
    kind: 'TemplateView',
    dataType: null,
    unitSymbol: null,
  },
  {
    code: 'FlareArea',
    displayName: 'FlareArea',
    path: '?template=FlareArea',
    kind: 'ElementTemplate',
    dataType: null,
    unitSymbol: null,
  },
  {
    code: 'HSE_401_Flare',
    displayName: 'HSE_401_Flare',
    path: null,
    kind: 'EventTemplate',
    dataType: null,
    unitSymbol: null,
  },
];
const Columns = [
  {
    name: 'EventId',
    dataType: 'String',
    isParameter: false,
    nullable: false,
    ordinal: 1,
    suggestedRole: 'Key',
  },
  {
    name: 'StartTime',
    dataType: 'DateTime',
    isParameter: false,
    nullable: false,
    ordinal: 2,
    suggestedRole: 'Start',
  },
  {
    name: 'EndTime',
    dataType: 'DateTime',
    isParameter: false,
    nullable: true,
    ordinal: 3,
    suggestedRole: 'End',
  },
  {
    name: 'Flare',
    dataType: 'String',
    isParameter: false,
    nullable: true,
    ordinal: 4,
    suggestedRole: 'Text',
  },
  {
    name: 'Volume',
    dataType: 'Double',
    isParameter: false,
    nullable: true,
    ordinal: 5,
    suggestedRole: 'Value',
  },
  {
    name: 'Comment',
    dataType: 'String',
    isParameter: false,
    nullable: true,
    ordinal: 6,
    suggestedRole: null,
  },
];
const Rows = Array.from({ length: 5 }, (_, i) => [
  `EV-${String(i + 1)}`,
  `2026-11-0${String(i + 1)}T06:00:00Z`,
  `2026-11-0${String(i + 1)}T08:30:00Z`,
  `FL-${String((i % 2) + 1)}`,
  12.5 * (i + 1),
  i === 0 ? 'planned' : null,
]);

async function mockPi(page: Page): Promise<string[]> {
  const writes: string[] = [];
  await page.route(/\/api\/v1\/data-sources$/, async (route) => {
    if (route.request().method() !== 'GET') return route.fallback();
    const response = await route.fetch();
    const sources = (await response.json()) as {
      code: string;
      transport: string;
    }[];
    await route.fulfill({
      response,
      json: sources.map((source) => (source.code === Connection ? { ...source, transport: 'PiSqlClient' } : source)),
    });
  });
  await page.route(/\/api\/v1\/data-sources\/\d+\/catalog/, async (route) => {
    const url = new URL(route.request().url());
    const search = (url.searchParams.get('search') ?? '').toLowerCase();
    await route.fulfill({
      json: {
        items: Root.filter((item) => item.displayName.toLowerCase().includes(search)),
        nextCursor: null,
      },
    });
  });
  await page.route(/\/api\/v1\/data-sources\/\d+\/objects\/columns/, (route) => route.fulfill({ json: Columns }));
  await page.route(/\/api\/v1\/data-sources\/\d+\/objects\/preview/, (route) =>
    route.fulfill({
      json: {
        columns: Columns.map(({ name, dataType, suggestedRole }) => ({
          name,
          dataType,
          suggestedRole,
        })),
        rows: Rows,
        elapsedMs: 41,
        truncated: false,
      },
    }),
  );
  // ⛔ Стенд не змінюється: будь-який запис майстра — перехоплено й записано (тест його не очікує).
  await page.route(/\/api\/v1\/(sources|entity-field-maps|collection-schedules)/, async (route) => {
    if (route.request().method() === 'GET') return route.fallback();
    writes.push(`${route.request().method()} ${new URL(route.request().url()).pathname}`);
    await route.fulfill({ status: 409, json: { code: 'e2e.blocked' } });
  });

  return writes;
}

test.describe('piWizard: майстер «Add PI data», з’єднання, сторінка сутності', () => {
  test.skip(EntityId === 0, 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  for (const viewport of [
    { width: 1366, height: 768 },
    { width: 1600, height: 900 },
  ]) {
    test(`piWizard: з’єднання → майстер, кроки 1–3 — ${String(viewport.width)} px`, async ({ page }) => {
      test.slow();
      await page.setViewportSize(viewport);
      const writes = await mockPi(page);
      await signIn(page);
      await page.goto('/admin/sources');

      // Екран 1 (F294): з'єднання — ліворуч, праворуч те, що читається, зі стовпцем «Writes to».
      await expect(page.locator('[data-connection-entity="E2E_FLARE_EVENTS"]')).toBeVisible({ timeout: 30_000 });
      await expect(page.locator('[data-reads]').getByRole('columnheader', { name: 'Writes to' })).toBeVisible();
      await page.locator(`[data-nav-connection="${Connection}"]`).click();
      const card = page.locator(`[data-connection-page="${Connection}"]`);
      await expect(card.locator('[data-connection-entity="E2E_FLARE_EVENTS"]')).toBeVisible({ timeout: 30_000 });
      await shot(page, `sources-${String(viewport.width)}`);

      // Екран 2: вʼюхи RTQP — типовий шлях; вибір показує 5 рядків попереднього перегляду.
      await card.locator(`[data-add-pi-data="${Connection}"]`).click();
      const dialog = page.getByRole('dialog').filter({ has: page.locator('[data-wizard-steps]') });
      await expect(dialog).toBeVisible({ timeout: 30_000 });
      await expect(dialog.locator('[data-wizard-step="0"]')).toHaveAttribute('data-wizard-step-state', 'on');
      await dialog.locator(`[data-wizard-item="${View}"]`).click();
      await expect(dialog.locator(`[data-wizard-item="${View}"]`)).toHaveAttribute('data-wizard-selected', 'true');
      const preview = dialog.locator('[data-wizard-preview]');
      await expect(preview.locator('tbody tr')).toHaveCount(5);
      await expect(preview).toContainText('EV-1');
      await expect(dialog.locator('[data-wizard-next]')).toBeEnabled();
      await shot(page, `wizard-source-${String(viewport.width)}`);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);

      // Екран 3: колонки з ролями; «Comment» без підказаної ролі — не вибрано.
      await dialog.locator('[data-wizard-next]').click();
      await expect(dialog.locator('[data-wizard-column="EventId"]')).toBeVisible();
      await expect(dialog.locator('[data-wizard-column="Comment"]')).toHaveAttribute('data-wizard-column-selected', 'false');
      await expect(dialog.locator('[data-wizard-chosen-count]')).toContainText('5');
      await expect(dialog.locator('[data-wizard-problems]')).toHaveCount(0);
      await shot(page, `wizard-columns-${String(viewport.width)}`);

      // Екран 4: три шляхи «куди писати».
      await dialog.locator('[data-wizard-next]').click();
      await expect(dialog.locator('[data-wizard-dest-card]')).toHaveCount(3);
      await shot(page, `wizard-destination-${String(viewport.width)}`);

      // Скасувати є лише на першому кроці; далі майстер закривається Escape (нічого не збережено).
      await page.keyboard.press('Escape');
      await expect(page.locator('[data-wizard-steps]')).toHaveCount(0);
      expect(writes).toEqual([]);
    });
  }

  for (const viewport of [
    { width: 1366, height: 768 },
    { width: 1600, height: 900 },
  ]) {
    test(`piWizard: вікно розтягується за кут і розгортається — ${String(viewport.width)} px`, async ({ page }) => {
      test.slow();
      await page.setViewportSize(viewport);
      await mockPi(page);
      await signIn(page);
      await page.goto(`/admin/sources?panel=${Connection}`);
      await page.locator(`[data-add-pi-data="${Connection}"]`).click({ timeout: 30_000 });
      const dialog = page.getByRole('dialog').filter({ has: page.locator('[data-wizard-steps]') });
      await expect(dialog).toBeVisible({ timeout: 30_000 });
      await dialog.locator(`[data-wizard-item="${View}"]`).click();
      await expect(dialog.locator('[data-wizard-preview] tbody tr')).toHaveCount(5);
      const widthOf = async (): Promise<number> => (await dialog.boundingBox())?.width ?? 0;
      const before = await widthOf();
      await shot(page, `normal-${String(viewport.width)}`);

      // Кут: тягнемо вліво-вгору — вікно по центру, тож ширина зменшується на подвоєне зміщення (1280 → ~1080 px, < 90 % екрана), висота — на зміщення.
      const box = (await dialog.boundingBox())!;
      const corner = (await dialog.locator('[data-wizard-resize="se"]').boundingBox())!;
      await page.mouse.move(corner.x + corner.width / 2, corner.y + corner.height / 2);
      await page.mouse.down();
      await page.mouse.move(corner.x - 100, corner.y - 40, { steps: 5 });
      await page.mouse.up();
      const dragged = await widthOf();
      expect(dragged).toBeLessThan(before - 100);
      expect(dragged).toBeLessThan(viewport.width * 0.9);
      expect((await dialog.boundingBox())!.height).toBeLessThan(box.height);

      // Розгорнути: ≥ 90 % екрана, без горизонтального скролу сторінки; повернення — до протягнутого розміру.
      await dialog.locator('[data-wizard-maximize]').click();
      expect(await widthOf()).toBeGreaterThanOrEqual(viewport.width * 0.9);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      await shot(page, `maximized-${String(viewport.width)}`);

      // Розмір живе в сесії: після повторного відкриття вікно лишається розгорнутим.
      await page.keyboard.press('Escape');
      await expect(page.locator('[data-wizard-steps]')).toHaveCount(0);
      await page.locator(`[data-add-pi-data="${Connection}"]`).click();
      await expect(dialog).toBeVisible({ timeout: 30_000 });
      expect(await widthOf()).toBeGreaterThanOrEqual(viewport.width * 0.9);
      await dialog.locator('[data-wizard-maximize]').click();
      // «Повернути» — до розміру, який був до розгортання (протягнутого), а не до типового.
      expect(Math.abs((await widthOf()) - dragged)).toBeLessThanOrEqual(2);
      expect(await widthOf()).toBeLessThan(viewport.width * 0.9);
    });
  }
  test('piWizard: сторінка сутності — ланцюг і повноширинна таблиця подій (екран 6)', async ({ page }) => {
    test.slow();
    await page.setViewportSize({ width: 1366, height: 768 });
    await signIn(page);
    await page.goto('/admin/sources');
    await page.locator('[data-entity-open="E2E_FLARE_EVENTS"]').click({ timeout: 30_000 });

    await expect(page).toHaveURL(new RegExp(`entity=${String(EntityId)}`));
    const entity = page.locator('[data-source-entity-page="E2E_FLARE_EVENTS"]');
    await expect(entity).toBeVisible({ timeout: 30_000 });
    for (const node of ['source', 'key', 'target']) await expect(entity.locator(`[data-chain-node="${node}"]`)).toBeVisible();
    const events = entity.locator('[data-source-entity-events]');
    await expect(events).toContainText('E2E flaring one', { timeout: 30_000 });
    const width = await events.evaluate((node) => node.getBoundingClientRect().width);
    const pageWidth = await entity.evaluate((node) => node.getBoundingClientRect().width);
    expect(width).toBeGreaterThan(pageWidth * 0.95);
    await shot(page, 'entity-1366');
    await page.setViewportSize({ width: 1600, height: 900 });
    await shot(page, 'entity-1600');

    await entity.locator('[data-source-entity-back]').click();
    await expect(page.locator('[data-all-connections]')).toBeVisible();
  });
});

async function shot(page: Page, name: string): Promise<void> {
  const file = `piwizard-${name}.png`;
  await page.screenshot({ path: test.info().outputPath(file) });
  if (ReportDir !== '') {
    mkdirSync(ReportDir, { recursive: true });
    await page.screenshot({ path: path.join(ReportDir, file) });
  }
}

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first()).toBeVisible({
    timeout: 30_000,
  });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), {
    timeout: 30_000,
  });
}

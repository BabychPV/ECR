import { mkdir } from 'node:fs/promises';
import path from 'node:path';
import { expect, test, type Page, type Route } from '@playwright/test';

/**
 * source-test-hang (defect-2026-12-09, «Доповнення» + п. 4 виправлення): «Проверить подключение» на картці з'єднання
 * — без вікна з причиною; хід і результат — у штатному сповіщенні `source-test-<code>`.
 *
 * ⚠ Мокається ЛИШЕ `POST /api/v1/data-sources/<id>/test` (`page.route`): справжнього PI на стенді немає, а саме
 * поведінку відповіді (затримка, тайм-аут сервера, тиша) тут і треба задати. Решта — живий стенд: вхід, перелік,
 * шухляда, каталог текстів. З'єднання створюється через API (як у `screenshots.spec.ts`) і прибирається у `finally`.
 * Клієнтський тайм-аут (105 с) доведено у vitest (`sourceTest.test.tsx`, фальшиві таймери) — тут без справжнього
 * очікування.
 *
 * Перевірки мовонезалежні: `data-source-test` / `data-source-test-result` / `data-source-test-stop` (`sourceTest.tsx`).
 * Знімки (1366×768 і 1600×900): `test-results/source-test-hang/` відносно `src/Ecr.Web`.
 *
 * Запуск (стенд — `tools/e2e-stand.ps1`): `npx playwright test sourceTestNotify`.
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

const ShotDirectory = path.resolve('test-results', 'source-test-hang');

const Viewports = [
  { width: 1366, height: 768 },
  { width: 1600, height: 900 },
] as const;

const TestRoute = '**/api/v1/data-sources/*/test';

interface Created {
  readonly id: number;
  readonly code: string;
  readonly rowVersion: string;
}

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

/** Нове з'єднання (унікальний код: впалий прогін не ламає наступний через `dataSourceCodeTaken`). */
async function createConnection(page: Page): Promise<Created> {
  const code = `E2E_TEST_HANG_${Date.now()}`;
  const created = await page.request.post('/api/v1/data-sources', {
    data: {
      code,
      nameL10n: { en: 'E2E PI hang' },
      transport: 'PiWebApi',
      endpoint: 'https://pi.e2e.invalid/piwebapi',
      catalog: 'E2E_AF',
      maxParallel: 4,
    },
  });
  expect(created.status(), `створення з'єднання: ${await created.text()}`).toBe(201);
  const body = (await created.json()) as { id: number; rowVersion: string };

  return { id: body.id, code, rowVersion: body.rowVersion };
}

async function removeConnection(page: Page, source: Created): Promise<void> {
  await page.unrouteAll({ behavior: 'ignoreErrors' });
  const removed = await page.request.delete(`/api/v1/data-sources/${source.id}`, {
    headers: { 'If-Match': `"${source.rowVersion}"` },
  });
  expect(removed.ok(), `прибирання з'єднання: ${removed.status()}`).toBe(true);
}

async function openCard(page: Page, code: string): Promise<void> {
  await page.goto(`/admin/sources?panel=${code}`);
  await expect(page.locator('[data-test-connection]'), 'кнопка перевірки на картці').toBeVisible({ timeout: 30_000 });
}

/** Ворота відповіді: маршрут чекає, доки тест не відпустить, — щоб зняти й перевірити стан «йде». */
function gate(): { wait: Promise<void>; open: () => void } {
  let open: () => void = () => undefined;
  const wait = new Promise<void>((resolve) => {
    open = resolve;
  });

  return { wait, open };
}

function fulfillJson(route: Route, body: unknown): Promise<void> {
  return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body) });
}

async function shot(page: Page, name: string): Promise<void> {
  await mkdir(ShotDirectory, { recursive: true });
  const file = path.join(ShotDirectory, `${name}-${page.viewportSize()?.width ?? 0}x${page.viewportSize()?.height ?? 0}.png`);
  await page.screenshot({ path: file });
  console.log(`[source-test-hang] знімок: ${file}`);
}

test.describe('Перевірка з’єднання: без вікна, статус у сповіщенні (source-test-hang)', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає. Стенд: tools/e2e-stand.ps1.');

  test('(a) затримана відповідь: сповіщення ходу, потім успіх; вікна з причиною немає', async ({ page }) => {
    test.setTimeout(180_000);
    await signIn(page);
    const source = await createConnection(page);

    try {
      for (const viewport of Viewports) {
        await page.setViewportSize(viewport);
        await openCard(page, source.code);

        const answer = gate();
        let requests = 0;
        await page.unrouteAll({ behavior: 'ignoreErrors' });
        await page.route(TestRoute, async (route) => {
          requests += 1;
          await answer.wait;
          await fulfillJson(route, { ok: true, entities: 20000, error: null });
        });

        await page.locator('[data-test-connection]').click();

        // Вікна з причиною немає: жодного поля вводу в діалозі, запит пішов одразу.
        await expect(page.locator('[data-source-test-stop]')).toBeVisible();
        await expect(page.locator('[role="dialog"] textarea')).toHaveCount(0);
        await expect(page.locator('[data-test-connection]')).toBeDisabled();
        await shot(page, 'loading');

        // Повторний натиск, поки йде, другого запиту не шле (кнопка вимкнена).
        await page.locator('[data-test-connection]').click({ force: true });
        answer.open();

        const ok = page.locator(`[data-source-test="${source.code}"][data-source-test-result="ok"]`);
        await expect(ok).toBeVisible({ timeout: 15_000 });
        await expect(ok).toContainText(/20[\s,. ]?000/);
        expect(requests, 'один натиск — один запит').toBe(1);
        await shot(page, 'success');
        await expect(page.locator('[data-test-connection]')).toBeEnabled();
      }
    } finally {
      await removeConnection(page, source);
    }
  });

  test('(b) серверний дедлайн: текст тайм-ауту з секундами', async ({ page }) => {
    test.setTimeout(180_000);
    await signIn(page);
    const source = await createConnection(page);

    try {
      for (const viewport of Viewports) {
        await page.setViewportSize(viewport);
        await openCard(page, source.code);
        await page.unrouteAll({ behavior: 'ignoreErrors' });
        await page.route(TestRoute, (route) =>
          fulfillJson(route, { ok: false, entities: 0, error: 'timeout', messageKey: 'integration.test.timeout', timeoutSeconds: 90 }),
        );

        await page.locator('[data-test-connection]').click();

        const timeout = page.locator(`[data-source-test="${source.code}"][data-source-test-result="timeout"]`);
        await expect(timeout).toBeVisible({ timeout: 15_000 });
        await expect(timeout).toContainText('90');
        await expect(timeout).not.toContainText('integration.test');
        await shot(page, 'timeout');
        await expect(page.locator('[data-test-connection]')).toBeEnabled();
      }
    } finally {
      await removeConnection(page, source);
    }
  });

  test('(c) сервер мовчить: «Отменить» у сповіщенні перериває запит і повертає кнопку', async ({ page }) => {
    test.setTimeout(120_000);
    await signIn(page);
    const source = await createConnection(page);

    try {
      await openCard(page, source.code);
      await page.route(TestRoute, () => new Promise<void>(() => undefined));
      const aborted = page.waitForEvent('requestfailed', (request) => request.url().includes(`/api/v1/data-sources/${source.id}/test`));

      await page.locator('[data-test-connection]').click();
      await page.locator('[data-source-test-stop]').click();

      await aborted;
      await expect(page.locator(`[data-source-test="${source.code}"][data-source-test-result="aborted"]`)).toBeVisible();
      await expect(page.locator('[data-test-connection]')).toBeEnabled();
    } finally {
      await removeConnection(page, source);
    }
  });

  test('(d) перехід з екрана під час перевірки не губить результат', async ({ page }) => {
    test.setTimeout(120_000);
    await signIn(page);
    const source = await createConnection(page);

    try {
      await openCard(page, source.code);
      const answer = gate();
      await page.route(TestRoute, async (route) => {
        await answer.wait;
        await fulfillJson(route, { ok: true, entities: 7, error: null });
      });

      await page.locator('[data-test-connection]').click();
      await expect(page.locator('[data-source-test-stop]')).toBeVisible();

      // Перехід усередині застосунку (без перезавантаження — інакше зникла б і сама вкладка з запитом).
      await page.evaluate(() => {
        window.history.pushState({}, '', '/');
        window.dispatchEvent(new PopStateEvent('popstate'));
      });
      await expect(page.locator('[data-test-connection]')).toHaveCount(0);

      answer.open();
      await expect(page.locator(`[data-source-test="${source.code}"][data-source-test-result="ok"]`)).toBeVisible({ timeout: 15_000 });
    } finally {
      await removeConnection(page, source);
    }
  });
});

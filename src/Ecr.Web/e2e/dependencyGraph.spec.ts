import { expect, test, type Page } from '@playwright/test';

/**
 * `B179 L5`: екран «Граф залежностей» (`/admin/dependency-graph`) на живому стенді.
 *
 * Що доводиться тут, а не у vitest: справжній `GET /api/v1/dependency-graph` і `GET /api/v1/document-sources` (право
 * `Calculation.ManageSourceBinding` у ролі `E2EAdmin`, `tools/e2e-stand.ps1`) стають рівнями з шаблонами стенда;
 * пункт меню є в групі «Configure»; шаблон-джерело HSE400 (якщо його заведено на стенді) має перемикачі джерела, а
 * відхилення підтвердження нічого не змінює.
 *
 * ✎ P-1208-DEPGRAPH-A (макет A): шаблони — вузли схеми за рівнями або плашки групи «Без зв'язків»; перемикачі — у
 * правій шторці, що відкривається кліком чи Enter по вузлу джерела; стрілка відкриває подробиці зв'язку.
 *
 * ⛔ Перемикачі в e2e НЕ натискаються до кінця: підтвердження скасовується. Справжня зміна ставить перерахунок залежних
 * документів стенда і пише в журнал безпеки — це доводять `DependencyGraphEndpointTests` (HTTP, реальний SQL).
 *
 * Запуск (стенд — `tools/e2e-stand.ps1`): `npx playwright test dependencyGraph.spec.ts`. ⚠ Файл написано, але в цій
 * гілці НЕ запускався (координатор проганяє пачкою).
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({
    timeout: 30_000,
  });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

test.describe('Граф залежностей: рівні, докази, перемикачі джерела (B179 L5)', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає. Стенд: tools/e2e-stand.ps1.');

  test('екран відкривається з меню, показує рівні й відповідь сервера; підтвердження скасовується без змін', async ({
    page,
  }) => {
    test.setTimeout(120_000);
    await signIn(page);

    const graphResponse = page.waitForResponse(
      (r) => r.url().includes('/api/v1/dependency-graph') && r.request().method() === 'GET',
    );
    const sourcesResponse = page.waitForResponse(
      (r) => r.url().includes('/api/v1/document-sources') && r.request().method() === 'GET',
    );
    await page.goto('/admin/dependency-graph');
    const graph = await graphResponse;
    const sourcesCall = await sourcesResponse;
    expect(sourcesCall.status(), 'GET /api/v1/document-sources').toBe(200);
    const sources = (await sourcesCall.json()) as { templateId: number }[];
    expect(graph.status(), 'GET /api/v1/dependency-graph').toBe(200);
    const body = (await graph.json()) as {
      revision: string;
      levels: { level: number; templateIds: number[] }[];
    };
    expect(body.revision.length).toBeGreaterThan(0);

    // Заголовок екрана — h1.
    await expect(page.getByRole('heading', { level: 1 })).toBeVisible({ timeout: 30_000 });
    if (body.levels.length === 0) {
      // Порожній граф — пояснення, а не порожнеча.
      await expect(page.getByRole('heading', { level: 2 })).toBeVisible();

      return;
    }

    // ✎ P-1208-DEPGRAPH-A (макет A): кожен шаблон сервера — вузол схеми або плашка групи «Без зв'язків».
    const templateIds = body.levels.flatMap((l) => l.templateIds);
    for (const id of templateIds) {
      await expect(page.locator(`[data-template-id="${String(id)}"]`), `шаблон ${String(id)} на екрані`).toHaveCount(1);
    }

    // Стрілка (якщо є зв'язки): клік — шторка подробиць зв'язку з «Чим доведено».
    const edges = page.locator('[data-testid^="dg-link-"] .ecr-dg-edge-hit');
    if ((await edges.count()) > 0) {
      await edges.first().dispatchEvent('click');
      await expect(page.locator('[data-testid^="link-"]')).toBeVisible();
      await page.keyboard.press('Escape');
      await expect(page.locator('[data-testid^="link-"]')).toBeHidden();
    }

    // Перемикачі джерела — лише в шторці джерела прямого посилання; на самій схемі їх немає.
    const recalc = /recalculate dependent|Пересчитывать зависимые|Тәуелді құжаттарды|перераховувати залежні/i;
    await expect(page.getByRole('switch', { name: recalc })).toHaveCount(0);
    if (sources.length === 0) return;

    // Вузол джерела: Tab-фокус і Enter відкривають подробиці (клавіатура, AC-3).
    const node = page.locator(`[data-template-id="${String(sources[0]?.templateId)}"]`);
    await node.focus();
    await page.keyboard.press('Enter');
    const drawer = page.locator(`[data-testid^="template-"]`);
    await expect(drawer).toBeVisible();
    const sw = page.getByRole('switch', { name: recalc });
    await expect(sw).toBeVisible();
    const before = await sw.isChecked();

    // Клік → діалог підтвердження з наслідком; «Скасувати» → стан не змінився, жодного PUT.
    const puts: string[] = [];
    page.on('request', (request) => {
      if (request.method() === 'PUT' && request.url().includes('/api/v1/document-sources/')) {
        puts.push(request.url());
      }
    });
    await sw.click();
    const cancel = page.getByRole('button', { name: /Cancel|Скасувати|Отмена|Бас тарту/ });
    await expect(cancel).toBeVisible();
    await cancel.click();
    await expect(cancel).toBeHidden();
    await expect(sw).toBeChecked({ checked: before });
    expect(puts, 'скасування підтвердження не має надсилати PUT').toHaveLength(0);

    // Esc закриває шторку.
    await page.keyboard.press('Escape');
    await expect(drawer).toBeHidden();
  });

  test('меню «Configure» має пункт «Граф залежностей», що веде на екран', async ({ page }) => {
    test.setTimeout(90_000);
    await signIn(page);
    await page.goto('/');

    const link = page.getByRole('link', { name: /Dependency graph|Граф зависимостей|Граф залежностей|Тәуелділіктер графы/ });
    await expect(link).toBeVisible({ timeout: 30_000 });
    await link.click();
    await expect(page).toHaveURL(/\/admin\/dependency-graph$/);
  });
});

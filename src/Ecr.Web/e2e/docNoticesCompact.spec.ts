import { mkdirSync } from 'node:fs';
import { expect, test, type Page } from '@playwright/test';

/**
 * ✎ D-584 (людина 28.11: «не подобається вікно/таблиця з помилками документа»): над сіткою смуги-матриці проблем
 * розрахунку більше НЕМАЄ — проблеми рахує кнопка Issues («N issues» / «N on this sheet · M in document»), а вкладка
 * Issues показує їх пунктами «ЩО · ДЕ · ЧОМУ · Перейти»; рядки «неактивні» — не проблема. Перший рядок сітки на 1440×900
 * видно без прокрутки; a11y вкладки Issues у світлій і темній темі (axe).
 *
 * ⚠ Відповідь `calculation-issues` підміняється в браузері (рядки «бракує входів» і «неактивні»): у стенді таких проблем
 * немає, а перевіряється розкладка й доступність. Модель пунктів тримає vitest (`documentIssuesModel.test.ts`).
 */
const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const ReportDir = process.env['ECR_E2E_REPORT_DIR'] ?? '';
const Suffix = String(Date.now() % 100000);

test.describe('docNoticesCompact: проблеми розрахунку — в Issues', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  test('docNoticesCompact: смуги немає, Issues рахує й пояснює проблеми розрахунку; сітка на першому екрані; axe light/dark', async ({ page }) => {
    test.setTimeout(240_000);
    await page.setViewportSize({ width: 1440, height: 900 });
    await signIn(page, Operator.user, Operator.password);

    await page.route(/\/api\/v1\/documents\/\d+\/calculation-issues/, async (route) => {
      const response = await route.fetch();
      const body = (await response.json()) as Record<string, unknown>;
      const month = Number(PeriodKey) % 100;
      // ✎ D-584: Issues показує лише таблиці, які людина бачить (`GET …/tables`), — рядки підміни в справжній таблиці.
      const documentId = /documents\/(\d+)\//.exec(route.request().url())?.[1] ?? '0';
      const tables = (await (await page.request.get(`/api/v1/documents/${documentId}/tables?periodKey=${PeriodKey}`)).json()) as { tableCode: string; sheetCopyId?: number | null }[];
      const tableCode = tables.find((table) => (table.sheetCopyId ?? null) === null)?.tableCode ?? `NOTICE-${Suffix}`;
      const row = (n: number, kind: string, extra: Record<string, unknown> = {}) => ({
        tableCode, sheetCopyId: null, rowNumber: n, rowKey: `N-${Suffix}-${String(n)}`, kind,
        methodologyCode: 'E2E', detectedAt: '2026-04-03T08:00:00Z', monthNumber: month, methodologyId: null, ...extra,
      });
      body['items'] = [row(1, 'MissingInputs'), row(2, 'MissingInputs'), row(3, 'RowInactive', { affectedCount: 3 })];
      await route.fulfill({ response, json: body });
    });

    await page.goto(`/?periodKey=${PeriodKey}`);
    const link = page.locator('[data-documents-table] [data-document-row] a').first();
    await expect(link, 'у переліку стенда немає документа').toBeVisible({ timeout: 30_000 });
    await link.click();

    // Смуги-матриці над сіткою немає, панелей місяців теж.
    await expect(page.getByTestId('document-calc-strip')).toHaveCount(0);
    await expect(page.getByTestId('document-calc-issues')).toHaveCount(0);
    const trigger = page.locator('[data-inspector-issues]');
    await expect(trigger, 'кнопка Issues не рахує проблем розрахунку').not.toHaveAttribute('data-inspector-issues', /^(none|0)$/, { timeout: 60_000 });

    // AC-0: перший рядок сітки — у вікні 1440×900 без прокрутки.
    const firstRow = page.locator('revo-grid .rgRow').first();
    await expect(firstRow, 'сітки немає').toBeVisible({ timeout: 60_000 });
    // ✎ b48 (флейк «перший рядок сітки нижче першого екрана»): рядок стає видимим раніше, ніж розкладка над сіткою
    // (кнопка Issues, смуги стану, панелі документа) встигає стабілізуватися після завантаження, і одноразовий замір
    // `boundingBox()` ловив проміжний стан. Перевіряємо кінцевий стан розкладки: низ першого рядка має опинитися в
    // першому екрані протягом 15 с — реальна «сітка нижче екрана» не минає і лишається червоною.
    await expect
      .poll(
        async () => {
          const box = await firstRow.boundingBox();

          return box === null ? 9999 : box.y + box.height;
        },
        { message: 'перший рядок сітки нижче першого екрана', timeout: 15_000, intervals: [250, 500, 1_000] },
      )
      .toBeLessThanOrEqual(900);
    await shot(page, 'docNoticesCompact-collapsed-1440');

    // Issues: пункт «бракує входів» — 2 рядки (неактивні не рахуються), з причиною й «Go to».
    await trigger.click();
    const aside = page.locator('aside[data-inspector="issues"]');
    await expect(aside).toBeVisible({ timeout: 15_000 });
    const whole = aside.getByTestId('issues-scope').getByText(/^(Whole document|Весь документ|Бүкіл құжат)/);
    if (await whole.isVisible()) await whole.click();
    const item = aside.locator('[data-issue-kind="calc"]').filter({ has: page.locator('[data-issue-count="2"]') }).first();
    await expect(item, 'пункту «бракує входів» (2 рядки) немає').toBeVisible({ timeout: 60_000 });
    await expect(item.locator('[data-issue-why]')).not.toBeEmpty();
    await expect(item.locator('[data-issue-go]')).toBeVisible();
    await shot(page, 'docNoticesCompact-issues-1440');
    expect(await axe(page), 'axe light').toEqual([]);

    // Темна тема (AC-4) — і повернути світлу: оператор спільний для всіх специфікацій.
    try {
      await preference(page, 'dark');
      await page.reload();
      await expect(page.locator('aside[data-inspector="issues"]')).toBeVisible({ timeout: 60_000 });
      await shot(page, 'docNoticesCompact-issues-dark-1440');
      expect(await axe(page), 'axe dark').toEqual([]);
    } finally {
      await preference(page, 'light');
    }
  });
});

async function axe(page: Page): Promise<string[]> {
  await page.addScriptTag({ path: 'node_modules/axe-core/axe.min.js' });

  return page.evaluate(async () => {
    const run = (window as unknown as {
      axe: { run: (c: Element, o: object) => Promise<{ violations: { id: string; nodes: { target: unknown[] }[] }[] }> };
    }).axe;
    const scope = document.querySelector('aside[data-inspector="issues"]') ?? document.body;
    const result = await run.run(scope, { runOnly: { type: 'tag', values: ['wcag2a', 'wcag2aa'] } });

    return result.violations.flatMap((v) => v.nodes.map((n) => `${v.id}: ${String(n.target.join(' '))}`));
  });
}

async function preference(page: Page, value: 'light' | 'dark'): Promise<void> {
  const response = await page.request.put('/api/v1/me/preferences/theme', {
    headers: { 'Content-Type': 'application/json' },
    data: JSON.stringify(value),
  });
  expect(response.ok(), `тема ${value}: ${String(response.status())}`).toBe(true);
}

async function shot(page: Page, name: string): Promise<void> {
  // Знімок — вкладення звіту Playwright (артефакт CI e2e-stand) і, з ECR_E2E_REPORT_DIR, файл.
  await test.info().attach(name, { body: await page.screenshot(), contentType: 'image/png' });
  if (ReportDir === '') return;
  mkdirSync(ReportDir, { recursive: true });
  await page.screenshot({ path: `${ReportDir}\\${name}.png` });
}

async function signIn(page: Page, user: string, password: string): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

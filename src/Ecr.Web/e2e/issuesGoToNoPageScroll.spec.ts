import { expect, test, type Page } from '@playwright/test';

/**
 * ✎ fx-live-b70-meds AC-2 (тестер b70, live doc 96, 1366 px): «Go to» в Issues зсував усю сторінку вниз на 251 px
 * (шапка документа й смуга місяців виходили за екран); шапка інспектора на 1366 була тісна — чип «Year 2026» обрізався
 * чипом адреси комірки. «Go to» має прокручувати лише сітку до комірки, а чипи шапки — не обрізати період.
 *
 * ⚠ Відповідь `calculation-issues` підміняється (рядок MissingInputs на справжній ключ рядка першої таблиці): у стенді
 * таких проблем немає. Запуск: workflow `e2e-stand` з `grep: issuesGoToNoPageScroll`.
 */
const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

test.describe('issuesGoToNoPageScroll: «Go to» не рухає сторінку', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  for (const [width, height] of [
    [1366, 640],
    [1600, 640],
  ] as const) {
    test(`issuesGoToNoPageScroll: ${String(width)}×${String(height)} — scrollY лишається 0, чип періоду не обрізаний`, async ({ page }) => {
      test.setTimeout(240_000);
      await page.setViewportSize({ width, height });
      await signIn(page);

      // Діагностика: хто прокручує сторінку (стек виклику) — потрапляє в текст помилки.
      await page.addInitScript(() => {
        const log: string[] = [];
        (window as unknown as { __scrollLog: string[] }).__scrollLog = log;
        const note = (what: string): void => void log.push(`${what} @ ${new Error().stack?.split('\n').slice(2, 6).join(' | ') ?? ''}`);
        const wrap = (target: object, name: string): void => {
          const original = (target as Record<string, (...args: unknown[]) => unknown>)[name];
          if (typeof original !== 'function') return;
          (target as Record<string, unknown>)[name] = function (this: unknown, ...args: unknown[]) {
            note(`${name}(${JSON.stringify(args).slice(0, 60)})`);
            return original.apply(this, args);
          };
        };
        wrap(window, 'scrollBy');
        wrap(window, 'scrollTo');
        wrap(Element.prototype, 'scrollIntoView');
        wrap(HTMLElement.prototype, 'focus');
      });

      await page.route(/\/api\/v1\/documents\/\d+\/calculation-issues/, async (route) => {
        const response = await route.fetch();
        const body = (await response.json()) as Record<string, unknown>;
        const documentId = /documents\/(\d+)\//.exec(route.request().url())?.[1] ?? '0';
        const tables = (await (await page.request.get(`/api/v1/documents/${documentId}/tables?periodKey=${PeriodKey}`)).json()) as {
          tableCode: string;
          tableInstanceId: number;
          sheetCopyId?: number | null;
        }[];
        const table = tables.find((candidate) => (candidate.sheetCopyId ?? null) === null);
        const slice = (await (await page.request.get(`/api/v1/documents/${documentId}/tables/${String(table?.tableInstanceId ?? 0)}/compact?periodKey=${PeriodKey}`)).json()) as {
          rows?: { k: string }[];
        };
        const rowKey = slice.rows?.at(-1)?.k ?? 'none';
        body['items'] = [
          {
            tableCode: table?.tableCode ?? 'none', sheetCopyId: null, rowNumber: 1, rowKey, kind: 'MissingInputs',
            methodologyCode: 'E2E', detectedAt: '2026-04-03T08:00:00Z', monthNumber: Number(PeriodKey) % 100, methodologyId: null,
          },
        ];
        await route.fulfill({ response, json: body });
      });

      await page.goto(`/?periodKey=${PeriodKey}`);
      const link = page.locator('[data-documents-table] [data-document-row] a').first();
      await expect(link, 'у переліку стенда немає документа').toBeVisible({ timeout: 30_000 });
      await link.click();
      await expect(page.locator('revo-grid .rgRow').first(), 'сітки немає').toBeVisible({ timeout: 60_000 });

      const trigger = page.locator('[data-inspector-issues]');
      await expect(trigger).not.toHaveAttribute('data-inspector-issues', /^(none|0)$/, { timeout: 60_000 });
      await trigger.click();
      const aside = page.locator('aside[data-inspector="issues"]');
      await expect(aside).toBeVisible({ timeout: 15_000 });
      const whole = aside.getByTestId('issues-scope').getByText(/^(Whole document|Весь документ|Бүкіл құжат)/);
      if (await whole.isVisible()) await whole.click();
      const go = aside.locator('[data-issue-go]').first();
      await expect(go, 'кнопки «Go to» немає').toBeVisible({ timeout: 60_000 });

      const before = await page.evaluate(() => window.scrollY);
      await go.click();
      // Перехід довершується за кілька кадрів (прокрутка сітки, фокус, підсвітка) — чекаємо, поки комірка стане у фокусі.
      await expect(page.locator('revo-grid revogr-focus').first()).toBeAttached({ timeout: 15_000 });
      await page.waitForTimeout(1_500);
      const after = await page.evaluate(() => window.scrollY);
      const scrollLog = await page.evaluate(() => (window as unknown as { __scrollLog: string[] }).__scrollLog.slice(-12).join('\n'));
      expect(after - before, `«Go to» зсунув сторінку на ${String(after - before)} px (було +251 на b70). Виклики:\n${scrollLog}`).toBe(0);

      // Шапка інспектора: чип періоду показаний ЦІЛИМ, чипи не налазять один на одного.
      const period = aside.locator('[data-inspector-period]');
      const address = aside.locator('[data-inspector-address]');
      await expect(address, 'адреса комірки в шапці інспектора не з’явилась').toBeVisible({ timeout: 15_000 });
      const clipped = await period.evaluate((element) => element.scrollWidth - element.clientWidth);
      expect(clipped, 'чип періоду обрізаний чипом адреси').toBeLessThanOrEqual(1);
      const a = await period.boundingBox();
      const b = await address.boundingBox();
      if (a === null || b === null) throw new Error('no box of a chip');
      // The address may stand beside the period or in a line of its own under it (F291).
      const apart = a.x + a.width <= b.x + 1 || a.y + a.height <= b.y + 1;
      expect(apart, `the period lies on the address: ${JSON.stringify([a, b])}`).toBe(true);
      await test.info().attach(`issuesGoTo-${String(width)}`, { body: await page.screenshot(), contentType: 'image/png' });
    });
  }
});

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Operator.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Operator.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

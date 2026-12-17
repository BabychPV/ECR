import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type Page } from '@playwright/test';

/**
 * ✎ fx-b82-ui-meds AC-0/AC-U (тестер b82, live Flert_real, 1366 px): на повноширинній сторінці з'єднання імена сутностей
 * обрізались («HSE_Thermaloxidizer_Limi…» ×2, неактивні — «HSE_Thermaloxidize…» ×3) — рядки не розрізнити. Правило: для БУДЬ-ЯКОГО
 * з'єднання ім'я сутності читається ПОВНІСТЮ (переноситься, не обрізається), а з довшою назвою сторінка не їде вбік.
 *
 * Сутності підмінено відповіддю `GET /api/v1/sources` (довгі імена, що різняться лише хвостом, активні й вимкнені) для перших двох
 * з'єднань стенда; стенд не змінюється. Запуск: workflow `e2e-stand` з `grep: sourceEntityNamesFit`.
 */
const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const ReportDir = process.env['ECR_E2E_REPORT_DIR'] ?? 'test-results';
const HasStand = (process.env['ECR_E2E_PERIOD'] ?? '') !== '';

const LongNames = [
  'HSE_Thermaloxidizer_Limit_gs_V',
  'HSE_Thermaloxidizer_Limit_t_V',
  'HSE_Thermaloxidizer_V',
  'HSE_Thermaloxidizer_Combustion_Chamber_Temperature_Limit_Upper_Hourly_Average_V',
  'HSE_Thermaloxidizer_Combustion_Chamber_Temperature_Limit_Lower_Hourly_Average_V',
];

interface Connection { id: number; code: string }

const Cases = [
  { width: 1366, height: 768, xl: false },
  { width: 1600, height: 900, xl: false },
  { width: 1366, height: 768, xl: true },
] as const;

test.describe('sourceEntityNamesFit: ім’я сутності читається повністю', () => {
  test.skip(!HasStand, 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  for (const view of Cases) {
    const name = `${String(view.width)}×${String(view.height)}${view.xl ? ' XL' : ''}`;
    test(`sourceEntityNamesFit: ${name} — імена не обрізані на двох з'єднаннях`, async ({ page }) => {
      test.setTimeout(240_000);
      await page.setViewportSize({ width: view.width, height: view.height });
      await signIn(page);
      if (view.xl) await page.addInitScript(() => { document.documentElement.style.fontSize = '125%'; });

      const connections = ((await (await page.request.get('/api/v1/data-sources')).json()) as Connection[]).slice(0, 2);
      expect(connections.length, 'на стенді немає з’єднань').toBeGreaterThan(0);

      await page.route(/\/api\/v1\/sources$/, async (route) => {
        const real = (await (await route.fetch()).json()) as Record<string, unknown>[];
        const added = connections.flatMap((connection, c) =>
          LongNames.map((label, index) => ({
            id: 900_000 + c * 100 + index,
            code: label,
            displayName: label,
            dataSourceId: connection.id,
            dataSourceCode: connection.code,
            transport: 'PiSqlClient',
            isActive: index % 2 === 0,
            entityPath: null,
            keyAttribute: null,
            lastRun: null,
            oldestGap: null,
            onMissingInSource: 'Keep',
            validFromAttribute: null,
            validToAttribute: null,
            validToInclusive: false,
            registryDefId: null,
          })),
        );
        await route.fulfill({ json: [...real, ...added] });
      });

      for (const connection of connections) {
        await page.goto(`/admin/sources?panel=${encodeURIComponent(connection.code)}`);
        const rows = page.locator('[data-entity-open]');
        await expect(rows.first(), `${connection.code}: таблиці сутностей немає`).toBeVisible({ timeout: 30_000 });
        for (const label of LongNames) {
          const link = page.locator(`[data-entity-open="${label}"]`);
          await expect(link, `${connection.code}: ${label} відсутня`).toBeVisible();
          const clipped = await link.evaluate((element) => {
            const style = getComputedStyle(element);
            const rect = element.getBoundingClientRect();
            const range = document.createRange();
            range.selectNodeContents(element);
            const text = range.getBoundingClientRect();

            return {
              overflowX: element.scrollWidth - element.clientWidth,
              ellipsis: style.textOverflow === 'ellipsis' && element.scrollWidth > element.clientWidth,
              textBeyond: text.right - rect.right,
              text: element.textContent ?? '',
            };
          });
          expect(clipped.text, `${connection.code}: текст імені`).toBe(label);
          expect(clipped.overflowX, `${name}, ${connection.code}, ${label}: ім'я обрізане (scrollWidth > clientWidth)`).toBeLessThanOrEqual(1);
          expect(clipped.ellipsis, `${name}, ${connection.code}, ${label}: ім'я з трикрапкою`).toBe(false);
          expect(clipped.textBeyond, `${name}, ${connection.code}, ${label}: текст виходить за рамку`).toBeLessThanOrEqual(1);
        }
        expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), `${name}: сторінка їде вбік`).toBe(true);

        // AC-2: вкладка «Events from PI» — кнопка «Save frequency» в одному рядку з вибором, верх і низ збігаються з полем.
        await page.goto(`/admin/sources?panel=${encodeURIComponent(connection.code)}&tab=events`);
        const frequency = page.locator('[data-source-event-frequency]').first();
        await expect(frequency, `${connection.code}: блоку частоти немає`).toBeVisible({ timeout: 30_000 });
        const select = await frequency.locator('input').first().boundingBox();
        const save = await frequency.locator('[data-source-event-frequency-save]').boundingBox();
        const hint = await frequency.locator('[data-source-event-frequency-hint]').boundingBox();
        expect(select, 'поле частоти').not.toBeNull();
        expect(save, 'кнопка «Save frequency»').not.toBeNull();
        expect(Math.abs((save?.y ?? 0) - (select?.y ?? 0)), `${name}, ${connection.code}: верх кнопки не збігається з полем`).toBeLessThanOrEqual(2);
        expect(Math.abs((save?.y ?? 0) + (save?.height ?? 0) - ((select?.y ?? 0) + (select?.height ?? 0))), `${name}, ${connection.code}: низ кнопки не збігається з полем`).toBeLessThanOrEqual(2);
        expect(hint?.y ?? 0, `${name}, ${connection.code}: підказка не під рядком`).toBeGreaterThanOrEqual((select?.y ?? 0) + (select?.height ?? 0) - 1);
        await page.screenshot({ path: path.join(ReportDir, `source-frequency-${String(view.width)}${view.xl ? '-xl' : ''}-${connection.code}.png`) });
        mkdirSync(ReportDir, { recursive: true });
        await page.screenshot({ path: path.join(ReportDir, `source-names-${String(view.width)}${view.xl ? '-xl' : ''}-${connection.code}.png`) });
      }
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

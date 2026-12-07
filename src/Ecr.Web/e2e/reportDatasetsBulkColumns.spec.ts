import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type Browser, type BrowserContext, type Page } from '@playwright/test';

/**
 * integ-rds-bulk-columns (AC-0, AC-1, AC-3, AC-5) проти РЕАЛЬНОГО стенда (`-Grep reportDatasetsBulkColumns`): набір
 * на 532 колонки (як «Test» над T3_00) — масовий вибір колонок, видалення однією дією, «Скасувати», одне збереження;
 * відгук на дію в таблиці колонок виміряно в самому браузері (клік → два кадри).
 *
 * ⛔ Без стенда файл ПАДАЄ (`beforeAll`), а не пропускається (honesty-guard, `globalSetup.ts`).
 * ⚠ Набір лишається у базі стенда чернеткою: видалення наборів у продукті немає; код унікальний на прогін.
 */
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const ShotsDir = process.env['ECR_E2E_SHOTS'] ?? '';
const Suffix = String(Date.now() % 10_000_000);
const Code = `E2eBulk${Suffix}`;
const Wide = 532;
/** Межа відгуку на дію в таблиці колонок (AC-1) — з запасом: стенд віддає dev-збірку Vite, а не мінімізовану (на ній відгук помітно коротший). */
const BudgetMs = 400;

const codeOf = (index: number): string => `C${String(index + 1).padStart(3, '0')}`;

async function signedIn(browser: Browser): Promise<BrowserContext> {
  const context = await browser.newContext({ viewport: { width: 1600, height: 900 } });
  const login = await context.request.post('/api/v1/login/local', {
    data: { userName: Admin.userName, password: Admin.password },
  });
  expect(login.ok(), `вхід ${Admin.userName}: ${String(login.status())} ${await login.text()}`).toBe(true);

  return context;
}

async function axe(page: Page, scopeSelector: string): Promise<string[]> {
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

/**
 * Скільки мілісекунд минає від кліку по елементу з `aria-label` до другого кадру після нього — виміряно всередині
 * сторінки, без обміну з Playwright: саме стільки вона «не відповідає».
 */
async function frames(page: Page, ariaLabel: string): Promise<number> {
  return page.evaluate(async (label) => {
    const element = document.querySelector<HTMLElement>(`[aria-label="${label}"]`);
    if (element === null) {
      throw new Error(`немає елемента ${label}`);
    }

    const started = performance.now();
    element.click();
    await new Promise<void>((resolve) => requestAnimationFrame(() => requestAnimationFrame(() => resolve())));
    return performance.now() - started;
  }, ariaLabel);
}
async function shot(page: Page, name: string): Promise<void> {
  if (ShotsDir === '') {
    return;
  }

  mkdirSync(ShotsDir, { recursive: true });
  for (const [width, height] of [
    [1366, 768],
    [1600, 900],
  ] as const) {
    await page.setViewportSize({ width, height });
    await page.locator('[data-dataset-matrix]').scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(ShotsDir, `${name}-${String(width)}.png`) });
  }
}

test.describe('reportDatasets: колонки набору на 532 колонках — вибір, видалення, відгук', () => {
  test.beforeAll(() => {
    if (PeriodKey === '') {
      throw new Error('стенда немає: в оточенні немає ECR_E2E_PERIOD (tools/e2e-stand.ps1)');
    }
  });

  test.describe.configure({ mode: 'serial', timeout: 300_000 });

  let editorUrl = '';

  test('відгук на видалення й переміщення колонки на 532 колонках', async ({ browser }) => {
    const admin = await signedIn(browser);
    const page = await admin.newPage();

    try {
      const spec = {
        schema: 1,
        code: Code,
        name: { en: `E2E bulk ${Suffix}`, ru: `E2E bulk ${Suffix}`, kz: `E2E bulk ${Suffix}` },
        description: null,
        consumer: null,
        columns: Array.from({ length: Wide }, (_, index) => ({ code: codeOf(index), kind: 'Number' })),
        sources: [],
      };
      const created = await admin.request.post('/api/v1/report-datasets', { data: spec });
      expect(created.ok(), `створення набору: ${String(created.status())} ${await created.text()}`).toBe(true);
      const { datasetId } = (await created.json()) as { datasetId: number };
      editorUrl = `/admin/report-datasets/${String(datasetId)}`;

      await page.goto(editorUrl);
      await expect(page.locator('[data-dataset-matrix] tbody tr').first()).toBeVisible({ timeout: 120_000 });
      await expect(page.locator('[data-dataset-matrix] tbody tr')).toHaveCount(Wide, { timeout: 120_000 });
      await shot(page, 'before-532');
      await page.setViewportSize({ width: 1600, height: 900 });

      const removeMs = await frames(page, `Remove column ${codeOf(299)}`);
      await expect(page.locator('[data-dataset-matrix] tbody tr')).toHaveCount(Wide - 1);
      const moveMs = await frames(page, `Move ${codeOf(10)} down`);

      console.log(`RDS-BULK timing (532 columns, in page): remove=${String(Math.round(removeMs))}ms move=${String(Math.round(moveMs))}ms`);
      expect(removeMs, 'видалення колонки: клік → кадр').toBeLessThan(BudgetMs);
      expect(moveMs, 'переміщення колонки: клік → кадр').toBeLessThan(BudgetMs);
    } finally {
      await admin.close();
    }
  });

  test('масовий вибір: діапазон, усі, видалення однією дією, скасування, одне збереження, axe', async ({ browser }) => {
    expect(editorUrl, 'перший тест створює набір').not.toBe('');
    const admin = await signedIn(browser);
    const page = await admin.newPage();

    try {
      const puts: string[] = [];
      page.on('request', (request) => {
        if (request.method() === 'PUT' && /\/draft$/.test(new URL(request.url()).pathname)) {
          puts.push(request.url());
        }
      });

      await page.goto(editorUrl);
      const rows = page.locator('[data-dataset-matrix] tbody tr');
      await expect(rows).toHaveCount(Wide, { timeout: 120_000 });
      const box = (code: string) => page.getByRole('checkbox', { name: `Select column ${code}` });
      const count = page.locator('[data-matrix-checked-count]');

      // Діапазон Shift + клік.
      await box(codeOf(9)).check();
      await box(codeOf(19)).click({ modifiers: ['Shift'] });
      await expect(count).toHaveText(`Columns selected: 11 of ${String(Wide)}`);

      // Усі, зняти, знову кілька.
      await page.getByRole('button', { name: 'Select all', exact: true }).click();
      await expect(count).toHaveText(`Columns selected: ${String(Wide)} of ${String(Wide)}`);
      await page.getByRole('button', { name: 'Clear selection' }).click();
      await expect(page.getByRole('button', { name: /^Remove selected/ })).toBeDisabled();

      for (const index of [100, 101, 102, 300, 301]) {
        await box(codeOf(index)).check();
      }
      await shot(page, 'after-bulk-bar');
      await page.setViewportSize({ width: 1600, height: 900 });
      expect(await axe(page, 'body'), 'axe: редактор з панеллю масових дій і діалогом, світла тема').toEqual([]);

      // Видалення вибраних: одне підтвердження, одна зміна — без жодного запиту до сервера.
      await page.getByRole('button', { name: 'Remove selected (5)' }).click();
      const dialog = page.getByRole('dialog', { name: 'Remove 5 columns?' });
      await expect(dialog).toBeVisible();
      expect(await axe(page, '[role="dialog"]'), 'axe: діалог підтвердження').toEqual([]);
      const before = Date.now();
      await dialog.getByRole('button', { name: 'Remove 5 columns' }).click();
      await expect(rows).toHaveCount(Wide - 5);
      console.log(`RDS-BULK bulk remove of 5: ${String(Date.now() - before)}ms to the rows gone`);
      expect(puts, 'масове видалення не шле запитів до збереження').toHaveLength(0);
      await expect(page.getByText('Unsaved changes', { exact: true }).first()).toBeVisible();

      // Скасувати: колонки повертаються на місця.
      await page.getByRole('button', { name: 'Undo', exact: true }).click();
      await expect(rows).toHaveCount(Wide);
      await expect(page.getByRole('button', { name: `Remove column ${codeOf(300)}` })).toBeVisible();

      // Знову видалити й зберегти: рівно один PUT, після перезавантаження колонок стільки ж.
      await box(codeOf(0)).check();
      await box(codeOf(1)).click({ modifiers: ['Shift'] });
      await page.getByRole('button', { name: 'Remove selected (2)' }).click();
      await page.getByRole('dialog', { name: 'Remove 2 columns?' }).getByRole('button', { name: 'Remove 2 columns' }).click();
      await expect(rows).toHaveCount(Wide - 2);
      const saved = page.waitForResponse(
        (response) => response.request().method() === 'PUT' && /\/draft$/.test(new URL(response.url()).pathname),
        { timeout: 60_000 },
      );
      await page.getByRole('button', { name: 'Save draft' }).click();
      expect((await saved).status(), 'збереження чернетки').toBe(200);
      expect(puts, 'одне збереження на всю масову дію').toHaveLength(1);

      await page.reload();
      await expect(rows).toHaveCount(Wide - 2, { timeout: 120_000 });
      await expect(page.getByRole('checkbox', { name: `Select column ${codeOf(0)}` })).toHaveCount(0);
    } finally {
      await admin.close();
    }
  });
});

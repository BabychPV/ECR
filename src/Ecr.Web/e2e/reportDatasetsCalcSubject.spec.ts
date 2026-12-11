import { expect, test, type Browser, type BrowserContext, type Page } from '@playwright/test';

/**
 * integ-calc-pi-3 AC-5 проти РЕАЛЬНОГО стенда (`-Grep reportDatasetsCalcSubject`): у діалозі нового джерела форма рядків
 * «External calculation» замінює шаблон / аркуш / таблицю вибором потоку розрахунку; «Still needed» називає потік;
 * сервер віддає перелік потоків (`GET /report-datasets/calc-subjects`) і каже, що вʼюхи `rpt.cs_<Код>` неіснуючого потоку
 * немає.
 *
 * ⛔ Без стенда файл ПАДАЄ (`beforeAll`), а не пропускається (honesty-guard, `globalSetup.ts`).
 * ⚠ Потоків розрахунку на стенді e2e немає (потік вимагає живого джерела PI/SQL), тому ПЕРЕЛІК для знімка підміняється
 * (`page.route`) двома потоками; справжня відповідь сервера перевіряється окремо до підміни, а колонки потоку — без неї.
 * Знімки 1366 і 1600 px — у `test-results/` (артефакт `e2e-stand-report-shard-*`).
 */
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const Suffix = String(Date.now() % 10_000_000);
const Code = `E2eCalc${Suffix}`;

const Streams = [
  { code: 'E2E_FLARE300', name: 'Flares, form 300', isActive: true, permitTypeCode: 'AIR', methodologyId: 1, methodologyCode: 'FLR' },
  { code: 'E2E_OLD', name: 'Old stream', isActive: false, permitTypeCode: null, methodologyId: 1, methodologyCode: 'FLR' },
];

async function signedIn(browser: Browser): Promise<BrowserContext> {
  const context = await browser.newContext({ viewport: { width: 1366, height: 768 } });
  const login = await context.request.post('/api/v1/login/local', { data: { userName: Admin.userName, password: Admin.password } });
  expect(login.ok(), `вхід ${Admin.userName}: ${String(login.status())}`).toBe(true);

  return context;
}

async function shot(page: Page, name: string): Promise<void> {
  for (const [width, height] of [
    [1366, 768],
    [1600, 900],
  ] as const) {
    await page.setViewportSize({ width, height });
    await page.screenshot({ path: test.info().outputPath(`${name}-${String(width)}.png`) });
  }

  await page.setViewportSize({ width: 1366, height: 768 });
}

test.describe('reportDatasets: джерело «External calculation»', () => {
  test.beforeAll(() => {
    if (PeriodKey === '') {
      throw new Error('стенда немає: в оточенні немає ECR_E2E_PERIOD (tools/e2e-stand.ps1)');
    }
  });

  test.describe.configure({ timeout: 300_000 });

  test('форма «External calculation» → перелік потоків → «Still needed» → вʼюхи потоку немає', async ({ browser }) => {
    const admin = await signedIn(browser);
    const page = await admin.newPage();

    try {
      // Справжній сервер: перелік потоків доступний і є масивом; колонки неіснуючого потоку — «вʼюхи немає».
      const real = await admin.request.get('/api/v1/report-datasets/calc-subjects');
      expect(real.ok(), `calc-subjects: ${String(real.status())}`).toBe(true);
      expect(Array.isArray(await real.json())).toBe(true);
      const columns = await admin.request.get('/api/v1/report-datasets/source-columns?shape=CalcSubject&calcSubjectCode=E2E_FLARE300');
      expect(columns.ok(), `source-columns: ${String(columns.status())}`).toBe(true);
      expect(await columns.json()).toMatchObject({ viewName: 'cs_E2E_FLARE300', exists: false });

      const created = await admin.request.post('/api/v1/report-datasets', {
        data: {
          schema: 1,
          code: Code,
          name: { en: `E2E calc ${Suffix}`, ru: `E2E calc ${Suffix}`, kz: `E2E calc ${Suffix}` },
          description: null,
          consumer: null,
          columns: [{ code: 'Emission', kind: 'Number' }],
          sources: [],
        },
      });
      expect(created.ok(), `створення набору: ${String(created.status())} ${await created.text()}`).toBe(true);
      const { datasetId } = (await created.json()) as { datasetId: number };

      await page.route('**/api/v1/report-datasets/calc-subjects', (route) => route.fulfill({ json: Streams }));
      await page.goto(`/admin/report-datasets/${String(datasetId)}`);
      await page.getByRole('button', { name: 'Add source' }).click({ timeout: 120_000 });
      const dialog = page.getByRole('dialog', { name: 'New source' });
      await expect(dialog).toBeVisible();

      await dialog.getByRole('textbox', { name: 'Row shape' }).click();
      await page.getByRole('option', { name: 'External calculation' }).click();
      await expect(dialog.getByRole('textbox', { name: 'Template' })).toHaveCount(0);
      await expect(dialog.locator('[data-still-needed]')).toContainText('Calculation stream');

      await dialog.getByRole('textbox', { name: 'Calculation stream' }).click();
      await expect(page.getByRole('option', { name: 'Old stream (E2E_OLD) (switched off)' })).toBeVisible();
      await shot(page, 'calc-subject-list');
      await page.getByRole('option', { name: 'Flares, form 300 (E2E_FLARE300)' }).click();
      await expect(dialog.locator('[data-still-needed]')).toHaveCount(0);
      await shot(page, 'calc-subject-picked');

      // Сервер справжній: вʼюхи потоку на стенді немає — діалог каже це, джерело не додається.
      await dialog.getByRole('button', { name: 'Add source' }).click();
      await expect(dialog.getByText(/rpt\.cs_E2E_FLARE300/)).toBeVisible({ timeout: 60_000 });
    } finally {
      await admin.close();
    }
  });
});

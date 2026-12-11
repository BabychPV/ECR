import { execFileSync } from 'node:child_process';
import path from 'node:path';
import { expect, test, type Page, type Route } from '@playwright/test';

/**
 * «Зовнішні розрахунки» (✎ integ-calc-pi-4, DESIGN calc-universal-pi §7) на живому стенді.
 *
 * Тест 1 — РЕАЛЬНИЙ API стенда: пункт меню, редирект зі старого `/admin/flaring`, перелік потоків із міні-ланцюгом, ланцюг стану
 * потоку, вкладка налаштувань. Потік кладе `tools/e2e/flaring-seed.sql` (сирий SQL у тимчасову базу, як у `flaring.spec.ts`).
 *
 * Тест 2 — майстер «Новий потік» і ланцюг до «Розраховано». ⚠ МОКИ (`page.route`): на стенді немає PI-джерела, тому
 * підключення, представлення, перегляд його рядків, збереження потоку, ланцюг стану й синхронізацію віддає заглушка; усе інше
 * (оболонка, меню, права, перелік потоків) — справжнє. Реальне збереження потоку під справжній PI перевіряє `tools/calc-parity.ps1`
 * на живому стенді, не цей набір.
 *
 * Права — роль `E2EAdmin`. Знімки — 1366 і 1600 px.
 * Запуск: `npx playwright test externalCalculations.spec.ts` (стенд — `tools/e2e-stand.ps1 -Grep externalCalculations`).
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

function seed(tag: string): void {
  const server = process.env['ECR_E2E_SQL_SERVER'] ?? '';
  const database = process.env['ECR_E2E_SQL_DATABASE'] ?? '';
  const login = process.env['ECR_E2E_SQL_LOGIN'] ?? '';
  expect(server, 'ECR_E2E_SQL_SERVER (tools/e2e-stand.ps1)').not.toBe('');
  expect(database, 'ECR_E2E_SQL_DATABASE (tools/e2e-stand.ps1)').not.toBe('');
  expect(tag).toMatch(/^[A-Za-z0-9]+$/);
  const script = path.resolve(process.cwd(), '..', '..', 'tools', 'e2e', 'flaring-seed.sql');
  const args = ['-S', server, ...(login === '' ? ['-E'] : ['-U', login]), '-C', '-b', '-d', database, '-i', script, '-v', `Tag=${tag}`];
  try {
    execFileSync('sqlcmd', args, { encoding: 'utf8', stdio: 'pipe' });
  } catch (error) {
    const failure = error as { stdout?: string; stderr?: string };
    throw new Error(`sqlcmd (flaring-seed ${tag}): ${failure.stdout ?? ''} ${failure.stderr ?? ''}`);
  }
}

const json = (route: Route, body: unknown, status = 200): Promise<void> =>
  route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });

test('Зовнішні розрахунки: меню, редирект зі старого адреса, перелік, ланцюг і налаштування (реальний API)', async ({ page }) => {
  test.setTimeout(180_000);
  const tag = Date.now().toString(36).toUpperCase();
  seed(tag);
  const code = `E2E_FLARE_${tag}`;

  await page.setViewportSize({ width: 1366, height: 860 });
  await signIn(page);

  await page.getByRole('link', { name: 'External calculations' }).first().click();
  await expect(page).toHaveURL(/\/admin\/external-calculations/);
  await expect(page.getByRole('heading', { name: 'External calculations', level: 1 })).toBeVisible({ timeout: 30_000 });

  // Старий адрес — редирект із переносом параметрів.
  await page.goto(`/admin/flaring?q=${tag}`);
  await expect(page).toHaveURL(new RegExp(`/admin/external-calculations\\?q=${tag}`));
  const open = page.locator(`[data-subject-open="${code}"]`);
  await expect(open).toBeVisible({ timeout: 15_000 });

  // Міні-ланцюг у рядку: п'ять позначок, «Дозвіл» і «Звітні набори» ще недоступні (сервер не віддає цих кроків).
  const mini = open.locator('xpath=ancestor::tr').getByTestId('extcalc-minichain');
  await expect(mini.locator('[data-mini-step]')).toHaveCount(5, { timeout: 15_000 });
  await expect(mini.locator('[data-mini-step="permit"]')).toHaveAttribute('data-mini-state', 'unavailable');

  await open.click();
  const chain = page.getByTestId('extcalc-chain');
  await expect(chain.locator('[data-calc-step]')).toHaveCount(5, { timeout: 15_000 });
  await expect(chain.locator('[data-calc-step="permit"]')).toHaveAttribute('data-available', 'false');
  await expect(chain.locator('[data-calc-step="datasets"]')).toHaveAttribute('data-available', 'false');
  await expect(chain.locator('[data-calc-step="source"]')).toBeVisible();
  await page.screenshot({ path: test.info().outputPath('extcalc-chain-1366.png'), fullPage: true });
  await page.setViewportSize({ width: 1600, height: 900 });
  await page.screenshot({ path: test.info().outputPath('extcalc-chain-1600.png'), fullPage: true });

  // Налаштування: редактор читає справжню конфігурацію потоку.
  await page.getByRole('tab', { name: 'Settings' }).click();
  await expect(page.getByTestId('extcalc-editor')).toBeVisible({ timeout: 15_000 });
  await expect(page.getByLabel('Code', { exact: true })).toHaveValue(code);
});

test('Зовнішні розрахунки: новий потік заводиться лише через UI і проходить ланцюг до «Розраховано» (МОКИ джерела)', async ({ page }) => {
  test.setTimeout(180_000);
  let created: Record<string, unknown> | null = null;
  const NewId = 9001;

  await page.route('**/api/v1/data-sources', (route) => json(route, [{ id: 11, code: 'MOCK_SRC', isActive: true }]));
  await page.route('**/api/v1/sources', (route) =>
    json(route, [{ id: 21, dataSourceId: 11, kind: 'TemplateView', code: 'MOCK_VIEW', displayName: 'Mock view', entityPath: 'mock_view' }]),
  );
  await page.route('**/api/v1/methodologies', (route) => json(route, [{ id: 31, code: 'MOCK_METHOD', nameL10n: { values: { en: 'Mock methodology' } }, versions: [] }]));
  await page.route('**/api/v1/sources/11/views/mock_view/preview**', (route) =>
    json(route, {
      columns: ['EventId', 'Id', 'StartTime', 'Modified'],
      rows: [['1', 'R-1', '2097-01-01T00:00:00Z', '2097-01-02T00:00:00Z']],
      truncated: false,
    }),
  );
  await page.route('**/api/v1/calc-subjects/streams', async (route) => {
    created = { ...(route.request().postDataJSON() as Record<string, unknown>), id: NewId };
    await json(route, created);
  });
  await page.route('**/api/v1/calc-subjects', async (route) => {
    const real = (await (await route.fetch()).json()) as { items: unknown[]; canRun: boolean; canApprove: boolean };
    const items =
      created === null
        ? real.items
        : [...real.items, { id: NewId, code: created['code'], name: created['name'], methodologyId: 31, methodologyCode: 'MOCK_METHOD', dataSourceCode: 'MOCK_SRC', grain: 'Event', isActive: true }];
    await json(route, { ...real, items });
  });
  await page.route(`**/api/v1/calc-subjects/${String(NewId)}/pipeline`, (route) =>
    json(route, {
      subjectId: NewId,
      steps: [
        { step: 'source', count: 3, label: 'Succeeded', message: null },
        { step: 'stored', count: 3, label: null, message: null },
        { step: 'outsideProjects', count: 0, label: null, message: null },
        { step: 'openPeriods', count: 1, label: null, message: null },
        { step: 'calculatedPeriods', count: 1, label: null, message: null },
        { step: 'approvedPeriods', count: 0, label: null, message: null },
        { step: 'rejectedRows', count: 0, label: null, message: null },
        { step: 'results', count: 6, label: null, message: null },
      ],
    }),
  );
  await page.route(`**/api/v1/calc-subjects/${String(NewId)}/sync-state`, (route) =>
    json(route, { subjectId: NewId, lastStatus: 'Succeeded', sourceRows: 3, lastSyncAt: '2097-01-03T00:00:00Z', lastReconcileAt: '2097-01-03T00:00:00Z', watermarkModified: '2097-01-02T00:00:00Z', skippedDeletes: 0, deletedRows: 0, droppedSlots: 0, approvedConflicts: 0, deferredPeriods: [], dirtyPeriods: [], range: [], rangeChanged: false, message: null }),
  );
  await page.route(`**/api/v1/calc-subjects/${String(NewId)}/periods`, (route) => json(route, []));

  await page.setViewportSize({ width: 1366, height: 860 });
  await signIn(page);
  await page.goto('/admin/external-calculations');
  await page.getByTestId('extcalc-new').click();
  const editor = page.getByTestId('extcalc-editor');
  await expect(editor).toBeVisible({ timeout: 15_000 });
  await expect(page.getByTestId('extcalc-save')).toBeDisabled();

  const tag = Date.now().toString(36).toUpperCase();
  await page.getByLabel('Code', { exact: true }).fill(`E2E_NEW_${tag}`);
  await page.getByLabel('Name', { exact: true }).fill(`E2E new stream ${tag}`);
  await page.getByLabel('Methodology', { exact: true }).click();
  await page.getByRole('option', { name: /MOCK_METHOD/ }).click();
  await page.getByLabel('Connection', { exact: true }).click();
  await page.getByRole('option', { name: 'MOCK_SRC' }).click();
  await page.getByLabel('View', { exact: true }).click();
  await page.getByRole('option', { name: 'Mock view' }).click();
  await page.getByTestId('extcalc-preview').click();
  await expect(page.getByTestId('extcalc-preview-table')).toContainText('R-1');
  await page.getByLabel('Event ID column').fill('EventId');
  await page.getByLabel('Row key columns').fill('Id');
  await page.keyboard.press('Enter');
  await page.getByLabel('Schedule (cron)', { exact: false }).fill('0 3 * * *');
  await expect(page.getByTestId('extcalc-cron-text')).toHaveText('Every day at 03:00');
  await page.getByTestId('extcalc-fill-columns').click();
  await page.screenshot({ path: test.info().outputPath('extcalc-editor-1366.png'), fullPage: true });

  await expect(page.getByTestId('extcalc-save')).toBeEnabled();
  await page.getByTestId('extcalc-save').click();

  // Після збереження шторка веде на екран нового потоку: ланцюг до «Розраховано».
  await expect(page.getByTestId('extcalc-chain')).toBeVisible({ timeout: 15_000 });
  const calc = page.locator('[data-calc-step="calc"]');
  await expect(calc).toContainText('Result rows', { timeout: 15_000 });
  await expect(calc.locator('[data-step-state="ok"]')).toBeVisible();
  expect(created, 'тіло POST потоку').not.toBeNull();
  expect(created).toMatchObject({ dataSourceId: 11, sourceEntityId: 21, methodologyId: 31, eventIdColumn: 'EventId', keyColumns: ['Id'], scheduleCron: '0 3 * * *' });
  await page.setViewportSize({ width: 1600, height: 900 });
  await page.screenshot({ path: test.info().outputPath('extcalc-new-chain-1600.png'), fullPage: true });
});

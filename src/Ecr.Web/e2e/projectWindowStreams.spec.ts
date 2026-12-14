import { execFileSync } from 'node:child_process';
import path from 'node:path';
import { expect, test, type APIResponse, type Page } from '@playwright/test';

/**
 * ✎ project-window (етап 4): три нові екрани вікна проєкту на живому стенді — зі знімками у звіті (`testInfo.attach`):
 *
 * 1. «Return to work» — повернення ПОГОДЖЕНОГО місяця розрахунку в роботу (§7.6): кнопка лише з правом
 *    `Calculation.ReopenSubjectPeriod`, причина обов'язкова, після підтвердження місяць знову відкритий.
 * 2. «Strict rules for PI streams» у Project settings → General (§7.3): перегляд перед увімкненням, увімкнення й вимкнення
 *    з причиною; перегляд із порушенням «один потік — один об'єкт» — увімкнути не можна.
 * 3. «Delete project with all data…» (§7.8): блок даних потоків розрахунку з кількостями й рядок про погоджені місяці.
 *    Видалення тут НЕ підтверджується (його доводять `projectPurge.spec.ts` і SQL-тест `CalcSubjectStreamSqlTests`).
 *
 * Дані — вигадані (правило власника 10.12). Проєкт кожного тесту — клон проєкту стенда через API (із грантом власника
 * для `e2e-admin`), код — з унікальним Tag; потоки, погоджені місяці, рядки й розбіжності кладе
 * `tools/e2e/window-streams-seed.sql` через `sqlcmd` у тимчасову базу стенда (`ECR_E2E_SQL_*` виставляє
 * `tools/e2e-stand.ps1`): їх дає синк із PI, якого на стенді немає. Сценарій сіду обирає сам код проєкту (див. шапку сіду).
 *
 * Права: `e2e-admin` (роль `E2EAdmin`) права `Calculation.ReopenSubjectPeriod` НЕ має (каталог прав стенда не змінюється) —
 * перший тест цим доводить, що без права кнопки немає, а саме повернення виконує окремий користувач із роллю, яку тест
 * створює через API і прибирає за собою.
 *
 * Запуск: `npx playwright test projectWindowStreams.spec.ts` (стенд — `tools/e2e-stand.ps1 -Grep project-window-streams`).
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

async function signIn(page: Page, account: { user: string; password: string } = Admin): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(account.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(account.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  expect(response.ok(), `${what}: ${String(response.status())} ${await response.text()}`).toBe(true);
  const text = await response.text();
  return (text === '' ? null : JSON.parse(text)) as T;
}

/** Унікальний суфікс прогону: лише літери й цифри (сторож сіду й код проєкту). */
function newTag(): string {
  return `${Date.now().toString(36)}${Math.floor(Math.random() * 1296).toString(36).padStart(2, '0')}`.toUpperCase();
}

/**
 * Активний проєкт — клон проєкту стенда (найменший Id серед активних: клони інших специфікацій не беруться за основу).
 * ⚠ Клон припадає на НАСТУПНИЙ рік основи; два клони однієї основи мають однакові дати.
 */
async function cloneProject(page: Page, code: string): Promise<number> {
  const list = await ok<{ items: { id: number; code: string; status: string }[] }>(
    await page.request.get('/api/v1/projects?limit=100'),
    'перелік проєктів',
  );
  const source = list.items.filter((item) => item.status === 'Active').sort((a, b) => a.id - b.id)[0];
  expect(source, 'у стенда немає активного проєкту').toBeDefined();

  const clone = await ok<{ projectId: number }>(
    await page.request.post(`/api/v1/projects/${String(source?.id)}/clone`, { data: { code } }),
    `клон проєкту ${code}`,
  );
  await ok(await page.request.post(`/api/v1/projects/${String(clone.projectId)}/activate`), `активація ${code}`);

  return clone.projectId;
}

/** Кладе вигадані дані потоків для проєктів цього Tag (`tools/e2e/window-streams-seed.sql`). */
function seed(tag: string): void {
  const server = process.env['ECR_E2E_SQL_SERVER'] ?? '';
  const database = process.env['ECR_E2E_SQL_DATABASE'] ?? '';
  const login = process.env['ECR_E2E_SQL_LOGIN'] ?? '';
  expect(server, 'ECR_E2E_SQL_SERVER (tools/e2e-stand.ps1)').not.toBe('');
  expect(database, 'ECR_E2E_SQL_DATABASE (tools/e2e-stand.ps1)').not.toBe('');
  expect(tag).toMatch(/^[A-Za-z0-9]+$/);

  const script = path.resolve(process.cwd(), '..', '..', 'tools', 'e2e', 'window-streams-seed.sql');
  const args = ['-S', server, ...(login === '' ? ['-E'] : ['-U', login]), '-C', '-b', '-d', database, '-i', script, '-v', `Tag=${tag}`];
  try {
    execFileSync('sqlcmd', args, { encoding: 'utf8', stdio: 'pipe' });
  } catch (error) {
    const failure = error as { stdout?: string; stderr?: string };
    throw new Error(`sqlcmd (window-streams-seed ${tag}): ${failure.stdout ?? ''} ${failure.stderr ?? ''}`);
  }
}

/** Шторка суб'єкта на «Зовнішні розрахунки», вкладка «Періоди й рядки». */
async function openSubjectPeriods(page: Page, tag: string, code: string): Promise<void> {
  await page.goto(`/admin/flaring?q=${tag}`);
  const open = page.locator(`[data-subject-open="${code}"]`);
  await expect(open).toBeVisible({ timeout: 30_000 });
  await open.click();
  await page.getByRole('tab', { name: 'Periods and rows' }).click();
}

interface SubjectPeriod {
  readonly periodKey: number;
  readonly status: string;
}

test('project-window-streams: «Return to work» — без права кнопки немає; з правом причина обов\'язкова, місяць знову відкритий', async ({ page }, testInfo) => {
  test.setTimeout(240_000);
  const tag = newTag();
  const code = `E2E_WSR_${tag}`;
  // ⚠ Ім'я без «return»/«reopen»/«approve»: Playwright звіряє `name` підрядком, а кнопка меню користувача названа юзернеймом.
  const operator = { user: `e2e-wsr-${tag.toLowerCase()}`, issued: 'E2E-W1ndow-2026!', password: 'E2E-W1ndow-Work-2026!' };
  const roleCode = `E2EWSR${tag}`;
  const created = { roleId: 0, userId: 0 };

  await page.setViewportSize({ width: 1366, height: 860 });
  await signIn(page);

  try {
    await cloneProject(page, `E2EWR${tag}`);
    seed(tag);

    const subjects = await ok<{ items: { id: number; code: string }[]; canReopen?: boolean }>(
      await page.request.get('/api/v1/calc-subjects'),
      'перелік розрахунків',
    );
    const subject = subjects.items.find((item) => item.code === code);
    expect(subject, `суб'єкт ${code} не з'явився після сіду`).toBeDefined();
    const subjectId = subject?.id ?? 0;
    const periodsUrl = `/api/v1/calc-subjects/${String(subjectId)}/periods`;
    const seeded = await ok<SubjectPeriod[]>(await page.request.get(periodsUrl), 'періоди до повернення');
    const approved = seeded.find((period) => period.status === 'Approved');
    expect(approved, 'сід не поклав погоджений місяць').toBeDefined();
    const key = String(approved?.periodKey ?? 0);

    // 1) e2e-admin права не має: погоджений місяць видно (дії вимкнені), кнопки повернення немає.
    expect(subjects.canReopen === true, 'e2e-admin несподівано має Calculation.ReopenSubjectPeriod').toBe(false);
    await openSubjectPeriods(page, tag, code);
    await expect(page.getByTestId(`flaring-approve-${key}`)).toBeDisabled({ timeout: 30_000 });
    await expect(page.getByTestId(`flaring-reopen-${key}`)).toHaveCount(0);
    await testInfo.attach('reopen-1-no-right', { body: await page.screenshot(), contentType: 'image/png' });

    // 2) Окремий користувач із правом — роль і запис створює e2e-admin через API; разовий пароль міняється одразу.
    const role = await ok<{ roleId: number }>(
      await page.request.post('/api/v1/roles', {
        data: {
          code: roleCode,
          nameL10n: { en: 'E2E window reopen' },
          permissionCodes: ['Calculation.View', 'Calculation.ReopenSubjectPeriod'],
        },
      }),
      'роль із правом повернення',
    );
    created.roleId = role.roleId;
    const user = await ok<{ userId: number }>(
      await page.request.post('/api/v1/users', {
        data: {
          userName: operator.user,
          provider: 'Local',
          sid: null,
          displayName: 'E2E window operator',
          initialPassword: operator.issued,
          roleCodes: [roleCode],
        },
      }),
      'користувач із правом повернення',
    );
    created.userId = user.userId;

    await page.context().clearCookies();
    await ok(
      await page.request.post('/api/v1/login/local', { data: { userName: operator.user, password: operator.issued } }),
      'перший вхід користувача',
    );
    await ok(
      await page.request.post('/api/v1/auth/change-password', {
        data: { currentPassword: operator.issued, newPassword: operator.password },
      }),
      'зміна разового пароля',
    );
    await page.context().clearCookies();
    await signIn(page, operator);

    // 3) З правом: кнопка є; причина обов'язкова.
    await openSubjectPeriods(page, tag, code);
    const reopen = page.getByTestId(`flaring-reopen-${key}`);
    await expect(reopen).toBeVisible({ timeout: 30_000 });
    await reopen.click();

    const dialog = page.getByRole('dialog').filter({ has: page.getByTestId('flaring-reopen-dialog') });
    await expect(dialog).toBeVisible();
    const confirm = dialog.locator('[data-dialog-primary]');
    await expect(confirm).toBeDisabled();
    await dialog.getByRole('textbox', { name: /Reason/i }).fill('   ');
    await expect(confirm, 'самі пробіли — не причина').toBeDisabled();
    await dialog.getByRole('textbox', { name: /Reason/i }).fill('e2e: source data corrected after approval');
    await expect(confirm).toBeEnabled();
    await testInfo.attach('reopen-2-dialog', { body: await page.screenshot(), contentType: 'image/png' });

    // 4) Підтвердження: місяць більше не погоджений — кнопки повернення немає, сервер віддає Open.
    await confirm.click();
    await expect(dialog).toBeHidden({ timeout: 30_000 });
    await expect(page.getByTestId(`flaring-reopen-${key}`)).toHaveCount(0, { timeout: 30_000 });
    await expect(page.getByTestId(`flaring-approve-${key}`)).toBeVisible();
    const after = await ok<SubjectPeriod[]>(await page.request.get(periodsUrl), 'періоди після повернення');
    expect(after.find((period) => String(period.periodKey) === key)?.status).toBe('Open');
    await testInfo.attach('reopen-3-returned', { body: await page.screenshot(), contentType: 'image/png' });
  } finally {
    // Користувач лишається без ролей (видалити його API не дає); роль видаляється ПІСЛЯ зняття (інакше 409).
    await page.context().clearCookies();
    const back = await page.request.post('/api/v1/login/local', { data: { userName: Admin.user, password: Admin.password } });
    if (back.ok()) {
      if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
      if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
    }
  }
});

test('project-window-streams: «Strict rules for PI streams» — перегляд, увімкнення й вимкнення з причиною', async ({ page }, testInfo) => {
  test.setTimeout(180_000);
  const tag = newTag();

  await page.setViewportSize({ width: 1366, height: 860 });
  await signIn(page);
  // Проєкт без потоків: перегляд чистий. Сід не потрібен.
  const projectId = await cloneProject(page, `E2EWC${tag}`);

  await page.goto(`/projects/${String(projectId)}/general`);
  const section = page.locator('[data-stream-rules]');
  await expect(section).toHaveAttribute('data-stream-rules', 'off', { timeout: 30_000 });
  await expect(section).toContainText('Off');

  // Увімкнення: перегляд без порушень; без причини кнопка вимкнена.
  await section.getByRole('button', { name: /Turn on strict rules/i }).click();
  const dialog = page.getByRole('dialog').filter({ has: page.locator('[data-stream-rules-dialog]') });
  await expect(dialog.locator('[data-stream-rules-clean]')).toBeVisible({ timeout: 30_000 });
  const primary = dialog.locator('[data-dialog-primary]');
  await expect(primary).toBeDisabled();
  await dialog.getByRole('textbox', { name: /Reason/i }).fill('e2e: one stream - one object from now on');
  await expect(primary).toBeEnabled();
  await testInfo.attach('stream-rules-1-preview-clean', { body: await page.screenshot(), contentType: 'image/png' });
  await primary.click();
  await expect(dialog).toBeHidden({ timeout: 30_000 });

  await expect(section).toHaveAttribute('data-stream-rules', 'on', { timeout: 30_000 });
  const turnOff = section.getByRole('button', { name: /Turn off strict rules/i });
  await expect(turnOff).toBeVisible();
  await expect(section.getByRole('button', { name: /Turn on strict rules/i })).toHaveCount(0);
  await testInfo.attach('stream-rules-2-on', { body: await page.screenshot(), contentType: 'image/png' });

  // Стан збережено на сервері, а не лише на екрані.
  await page.reload();
  await expect(section).toHaveAttribute('data-stream-rules', 'on', { timeout: 30_000 });

  // Вимкнення: перегляду немає, причина так само обов'язкова.
  await section.getByRole('button', { name: /Turn off strict rules/i }).click();
  await expect(dialog.locator('[data-stream-rules-dialog]')).toBeVisible({ timeout: 30_000 });
  await expect(dialog.locator('[data-stream-rules-check]')).toHaveCount(0);
  await expect(primary).toBeDisabled();
  await dialog.getByRole('textbox', { name: /Reason/i }).fill('e2e: back to the previous linking');
  await expect(primary).toBeEnabled();
  await testInfo.attach('stream-rules-3-turn-off-dialog', { body: await page.screenshot(), contentType: 'image/png' });
  await primary.click();
  await expect(dialog).toBeHidden({ timeout: 30_000 });

  await expect(section).toHaveAttribute('data-stream-rules', 'off', { timeout: 30_000 });
  await expect(section).toContainText('Off');
  await expect(section.getByRole('button', { name: /Turn on strict rules/i })).toBeVisible();
  await testInfo.attach('stream-rules-4-off', { body: await page.screenshot(), contentType: 'image/png' });
});

test('project-window-streams: «Strict rules for PI streams» — потік у двох проєктах із перетином дат: увімкнути не можна', async ({ page }, testInfo) => {
  test.setTimeout(180_000);
  const tag = newTag();
  const other = `E2EWV${tag}B`;

  await page.setViewportSize({ width: 1366, height: 860 });
  await signIn(page);
  // Два клони однієї основи — однакові дати; сід прив'язує один недовідковий потік до обох.
  const projectId = await cloneProject(page, `E2EWV${tag}A`);
  await cloneProject(page, other);
  seed(tag);

  await page.goto(`/projects/${String(projectId)}/general`);
  const section = page.locator('[data-stream-rules]');
  await expect(section).toHaveAttribute('data-stream-rules', 'off', { timeout: 30_000 });
  await section.getByRole('button', { name: /Turn on strict rules/i }).click();

  const dialog = page.getByRole('dialog').filter({ has: page.locator('[data-stream-rules-dialog]') });
  const blocked = dialog.locator('[data-stream-rules-blocked]');
  await expect(blocked).toBeVisible({ timeout: 30_000 });
  await expect(blocked).toContainText(`E2E_WSV_${tag}`);
  await expect(blocked).toContainText(other);
  await expect(dialog.locator('[data-stream-rules-clean]')).toHaveCount(0);

  // Причина є — кнопка однаково вимкнена: порушення треба прибрати.
  const primary = dialog.locator('[data-dialog-primary]');
  await dialog.getByRole('textbox', { name: /Reason/i }).fill('e2e: must stay blocked');
  await expect(primary).toBeDisabled();
  await testInfo.attach('stream-rules-5-violation', { body: await page.screenshot(), contentType: 'image/png' });

  // Сервер тієї ж думки: пряме ввімкнення повз діалог — 409, стан лишається «вимкнено».
  const forced = await page.request.put(`/api/v1/projects/${String(projectId)}/stream-enforcement`, {
    data: { level: 'Enforced', reason: 'e2e: must be refused' },
  });
  expect(forced.status(), await forced.text()).toBe(409);
});

test('project-window-streams: «Delete project with all data…» — блок даних потоків і рядок про погоджені місяці', async ({ page }, testInfo) => {
  test.setTimeout(180_000);
  const tag = newTag();
  const projectCode = `E2EWP${tag}`;

  await page.setViewportSize({ width: 1366, height: 900 });
  await signIn(page);
  const projectId = await cloneProject(page, projectCode);
  seed(tag);

  await page.goto(`/projects/${String(projectId)}/lifecycle`);
  await page.getByRole('button', { name: /Delete project with all data/i }).click();

  const dialog = page.getByRole('dialog');
  await expect(dialog.locator('[data-purge-irreversible]')).toBeVisible({ timeout: 30_000 });

  // Сід: 2 рядки потоку, 1 запуск, 2 результати, 1 розбіжність, 1 місяць (погоджений), 1 запис року проєкту-джерела.
  const counts = dialog.locator('[data-purge-stream-data]');
  await expect(counts).toBeVisible({ timeout: 30_000 });
  await expect(counts).toHaveText(
    'Stream rows: 2 · runs: 1 · results: 2 · discrepancies: 1 · months: 1 · source-project year records: 1',
  );
  await expect(dialog.locator('[data-purge-streams]')).toContainText(`E2E_WSP_${tag}`);
  await expect(dialog.locator('[data-purge-stream-approved]')).toHaveText(
    'Approved stream months that will be deleted without reopening: 1',
  );

  // Погоджений місяць потоку не блокує: після коду й причини кнопка доступна. Видалення НЕ підтверджується.
  const confirm = dialog.getByRole('button', { name: /Delete permanently/i });
  await expect(confirm).toBeDisabled();
  await dialog.getByRole('textbox', { name: /Reason/i }).fill('e2e: preview only');
  await dialog.getByRole('textbox', { name: /Type the project code/i }).fill(projectCode);
  await expect(confirm).toBeEnabled();

  await dialog.locator('[data-purge-stream-data]').scrollIntoViewIfNeeded();
  await testInfo.attach('purge-preview-streams', { body: await page.screenshot(), contentType: 'image/png' });
  await testInfo.attach('purge-preview-streams-dialog', { body: await dialog.screenshot(), contentType: 'image/png' });

  // Діалог закрито без підтвердження — проєкт на місці (перегляд і далі відповідає).
  await dialog.getByRole('button', { name: 'Cancel', exact: true }).click();
  await expect(dialog).toBeHidden();
  await ok(await page.request.get(`/api/v1/projects/${String(projectId)}/deletion-preview`), 'проєкт після закриття діалогу');
});

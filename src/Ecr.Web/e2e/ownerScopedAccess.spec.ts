import { randomBytes } from 'node:crypto';
import { expect, test, type APIRequestContext, type APIResponse, type Browser, type Page } from '@playwright/test';
import { openDocumentMore } from './documentMore';
import { openNoticeDetails } from './notices';
import { postWhenRecalcDone, submitWhenRecalcDone } from './calcIdle';

/**
 * P-1129-ACCESS (AC-0, AC-12): режим власника документа наскрізь на РЕАЛЬНОМУ сервері стенда.
 *
 * Власник створює документ → передає виконавцеві аркуш S1 → виконавець бачить лише цей документ і лише S1, «Надсилає
 * власнику», відкликає, надсилає знову → власник бачить «Мої задачі», погоджує; сторонній автор з тією самою роллю
 * документа не бачить (404); власник сам затверджує аркуш і сам повертає його (P-1201-OWNER-REOPEN); супервізор бачить подане й погоджує, але передач не видає; виконавець погодженого не відкликає.
 * Перемикач режиму — з картки проєкту адміністратором.
 */
// ✎ AC-45: адміністратор документів — окремий користувач стенда (Document.AdministerAll обходить заборони, тож не в E2EAdmin).
const Admin = { user: 'e2e-docadmin', password: 'E2E-D0cAdm1n-Work-2026!' };
const Enabled = (process.env['ECR_E2E_DOCUMENT'] ?? '') !== '';

interface Person {
  /** Id з відповіді створення (лише для людей, створених newPerson). */
  readonly id?: number;
  readonly user: string;
  readonly password: string;
  readonly name: string;
}

interface World {
  readonly projectId: number;
  readonly documentId: number;
  readonly periodKey: number;
  readonly owner: Person;
  readonly other: Person;
  readonly performer: Person;
  readonly supervisor: Person;
  readonly deputy: Person;
}

let world: World;

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

function randomPassword(): string {
  return `${randomBytes(12).toString('base64url')}-aA7!`;
}

async function signedIn(browser: Browser, who: { user: string; password: string }): Promise<Page> {
  const context = await browser.newContext({ viewport: { width: 1600, height: 1200 } });
  const page = await context.newPage();
  await page.goto('/login');
  await expect(page.getByRole('heading').first()).toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(who.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(who.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });

  return page;
}

async function newPerson(browser: Browser, api: APIRequestContext, tag: string, roles: readonly string[]): Promise<Person> {
  const stamp = `${tag}-${String(Date.now())}`;
  const issued = randomPassword();
  const person = { user: `test-${stamp}`, password: randomPassword(), name: `Test ${stamp}` };
  const created = await ok<{ userId: number }>(
    await api.post('/api/v1/users', {
      data: { userName: person.user, provider: 'Local', sid: null, displayName: person.name, initialPassword: issued, roleCodes: roles },
    }),
    `користувач ${tag}`,
  );
  const first = await browser.newContext();
  const page = await first.newPage();
  await page.goto('/login');
  await ok(await page.request.post('/api/v1/login/local', { data: { userName: person.user, password: issued } }), `вхід ${tag}`);
  await ok(
    await page.request.post('/api/v1/auth/change-password', { data: { currentPassword: issued, newPassword: person.password } }),
    `разовий пароль ${tag}`,
  );
  await first.close();

  return { ...person, id: created.userId };
}

function column(ordinal: number): Record<string, unknown> {
  return {
    headerL10n: { en: `C${String(ordinal)}` }, ordinal, dataType: 'Decimal', isRequired: false, isReadOnly: false, isHidden: false,
    precision: 18, scale: 4, defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null,
  };
}

async function arrange(browser: Browser): Promise<World> {
  const admin = await signedIn(browser, Admin);
  const api = admin.request;
  const stamp = String(Date.now());
  try {
    // Довідник колонки «Status» (P-1201-VERIFY-LIVE, AC-1): його запис обирає заступник із роллю лише на проєкт.
    const registryCode = `E2EOWN_${stamp}`;
    const registry = await ok<{ id: number }>(
      await api.post('/api/v1/registries', { data: { code: registryCode, nameL10n: { en: 'E2E equipment status' }, isTemporal: false } }), 'довідник');
    await ok(await api.post(`/api/v1/registries/${registryCode}/entries`, {
      data: { registryDefId: registry.id, code: 'RUN', display: { values: { en: 'E2E Running' } }, parentEntryId: null, levelCode: null, values: {} },
    }), 'запис довідника');

    const template = await ok<{ templateId: number }>(
      await api.post('/api/v1/templates', { data: { code: `E2EOwner${stamp}`, nameL10n: { en: `E2E owner ${stamp}` } } }), 'шаблон');
    const version = await ok<{ versionId: number }>(
      await api.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }), 'версія');
    const base = `/api/v1/template-versions/${String(version.versionId)}`;
    for (const n of [1, 2]) {
      await ok(await api.put(`${base}/sheets/S${String(n)}`, {
        data: { nameL10n: { en: `Sheet ${String(n)}` }, ordinal: n, isMandatory: true, isVisible: true, sheetGroup: null },
      }), `аркуш S${String(n)}`);
      const table = await ok<{ id: number }>(await api.put(`${base}/sheets/S${String(n)}/tables/T${String(n)}`, {
        data: { nameL10n: { en: `Table ${String(n)}` }, ordinal: 0, layoutKind: 'PerPeriodInstance', rowMode: 'Fixed', maxDynamicRows: null },
      }), `таблиця T${String(n)}`);
      await ok(await api.put(`${base}/tables/${String(table.id)}/columns/C1`, { data: column(1) }), 'колонка');
      if (n === 1) {
        await ok(await api.put(`${base}/tables/${String(table.id)}/columns/C2`, {
          data: {
            ...column(2), headerL10n: { en: 'Status' }, dataType: 'Lookup', precision: null, scale: null, lookupRegistryDefId: registry.id,
          },
        }), 'колонка довідника');
      }
      await ok(await api.put(`${base}/tables/${String(table.id)}/rows/R1`, {
        data: { labelL10n: { en: 'Row 1' }, ordinal: 1, rowKind: 'Item', parentRowKey: null, isReadOnly: false },
      }), 'рядок');
    }
    await ok(await api.post(`${base}/publish`, { data: { reason: 'e2e: owner access' } }), 'публікація');

    const policies = await ok<{ id: number; code: string }[]>(await api.get('/api/v1/projects/period-policies'), 'політики');
    const project = await ok<{ projectId: number }>(await api.post('/api/v1/projects', {
      data: {
        code: `E2EOwnerPrj${stamp}`, nameL10n: { en: `E2E owner project ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
        templateVersionId: version.versionId, periodPolicyId: (policies.find((p) => p.code === 'ECR-Standard') ?? policies[0])?.id,
        year: new Date().getUTCFullYear(),
      },
    }), 'проєкт');
    await ok(await api.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'активація');

    const authorRole = `test_OwnerAuthor_${stamp}`;
    await ok(await api.post('/api/v1/roles', {
      data: { code: authorRole, nameL10n: { en: 'Test owner author' }, permissionCodes: ['Document.View', 'Document.Create', 'Document.Submit', 'Document.Discuss', 'Registry.View'] },
    }), 'роль автора');
    const role = (await ok<{ id: number; code: string }[]>(await api.get('/api/v1/roles'), 'ролі')).find((r) => r.code === authorRole);
    const grants = await api.get(`/api/v1/roles/${String(role?.id)}/grants`);
    await ok(await api.put(`/api/v1/roles/${String(role?.id)}/grants`, {
      headers: { 'If-Match': grants.headers()['etag'] ?? '' },
      data: { grants: [{ resourceKind: 'Project', resourceId: project.projectId, level: 'Submit', isDeny: false }] },
    }), 'грант автора');

    const owner = await newPerson(browser, api, 'own', [authorRole]);
    const other = await newPerson(browser, api, 'oth', [authorRole]);
    const performer = await newPerson(browser, api, 'per', []);
    const supervisor = await newPerson(browser, api, 'sup', ['DocumentSupervisor']);
    // P-1201-DEPUTY: заступник — роль із датами (лише сьогодні) і областю «цей проєкт», як її видає форма користувача.
    const deputy = await newPerson(browser, api, 'dep', []);
    const today = new Date().toISOString().slice(0, 10);
    await ok(await api.put(`/api/v1/users/${String(deputy.id)}/roles`, {
      data: {
        roleCodes: ['DocumentDeputy'],
        validity: { DocumentDeputy: { validFrom: today, validTo: today } },
        scopes: { DocumentDeputy: { projects: [project.projectId] } },
      },
    }), 'роль заступника');

    // Документ створює ВЛАСНИК (не адмін): він і стає власником.
    const asOwner = await signedIn(browser, owner);
    const structure = await ok<{ sheets: { id: number }[] }>(await api.get(`${base}/structure`), 'структура');
    const document = await ok<{ documentId: number }>(await asOwner.request.post('/api/v1/documents', {
      data: { projectId: project.projectId, sheetDefIds: structure.sheets.map((s) => s.id), templateVersionId: version.versionId },
    }), 'документ власника');
    await asOwner.context().close();

    const calendar = await ok<{ periods: { periodKey: number; state: string }[] }>(
      await api.get(`/api/v1/projects/${String(project.projectId)}/periods`), 'календар');
    const periodKey = (calendar.periods.find((p) => p.state === 'Open') ?? calendar.periods[0])?.periodKey ?? 0;

    return { projectId: project.projectId, documentId: document.documentId, periodKey, owner, other, performer, supervisor, deputy };
  } finally {
    await admin.context().close();
  }
}

const documentUrl = (): string => `/documents/${String(world.documentId)}?periodKey=${String(world.periodKey)}`;

async function openDrawer(page: Page): Promise<void> {
  await page.goto(documentUrl());
  await openDocumentMore(page);
  await page.getByRole('menuitem', { name: 'Edit access' }).click();
  await expect(page.locator('[data-panel="edit-assignments"] [role="dialog"]')).toBeVisible({ timeout: 20_000 });
}

async function sendToOwner(page: Page): Promise<void> {
  await page.getByTestId('executor-strip-fill').click();
  await page.getByTestId('executor-strip-fill-confirm').click();
  await expect(page.getByTestId('executor-strip-recall')).toBeVisible({ timeout: 20_000 });
}

test.describe('Режим власника документа (P-1129-ACCESS)', () => {
  test.skip(!Enabled, 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');
  test.describe.configure({ mode: 'serial', timeout: 180_000 });

  test.beforeAll(async ({ browser }, testInfo) => {
    if (!Enabled) return;
    testInfo.setTimeout(180_000);
    world = await arrange(browser);
  });

  test('адміністратор бачить режим проєкту й вмикає режим власника з картки проєкту', async ({ browser }) => {
    const page = await signedIn(browser, Admin);
    await page.goto(`/projects/${String(world.projectId)}/lifecycle`);
    const row = page.locator('[data-lifecycle-action="access-mode"]');
    await expect(row).toBeVisible({ timeout: 30_000 });
    if ((await row.getAttribute('data-access-mode')) !== 'OwnerScoped') {
      await row.getByRole('button', { name: /Turn on owner mode/ }).click();
      await page.getByRole('dialog').getByRole('button', { name: /Turn on owner mode/ }).click();
    }
    await expect(row).toHaveAttribute('data-access-mode', 'OwnerScoped', { timeout: 20_000 });
    await expect(page.getByTestId('access-mode-current')).toHaveText('Document access: owner mode');
    await page.context().close();
  });

  test('сторонній автор документа не бачить, а проєкт — бачить; виконавець до передачі — 404', async ({ browser }) => {
    for (const who of [world.other, world.performer]) {
      const page = await signedIn(browser, who);
      // Виконавець без ролі й передачі не має права перегляду зовсім — 403 ще до документа.
      expect([403, 404]).toContain((await page.request.get(`/api/v1/documents/${String(world.documentId)}`)).status());
      await page.context().close();
    }
    const other = await signedIn(browser, world.other);
    expect((await other.request.get(`/api/v1/projects/${String(world.projectId)}/periods`)).status()).toBe(200);
    await other.context().close();
  });

  test('власник передає аркуш S1; виконавець бачить лише його', async ({ browser }) => {
    const owner = await signedIn(browser, world.owner);
    const { items: found } = await ok<{ items: { userId: number }[] }>(
      await owner.request.get(
        `/api/v1/documents/${String(world.documentId)}/edit-assignments/candidates?q=${encodeURIComponent(world.performer.name)}`), 'кандидат');
    await ok(await owner.request.post(`/api/v1/documents/${String(world.documentId)}/edit-assignments`, {
      data: { slice: { sheetCode: 'S1' }, recipientUserIds: found.map((f) => f.userId), isExclusive: true },
    }), 'передача');
    // Ліниво, але справжнім екраном: шторка показує передачу й дії власника.
    await openDrawer(owner);
    await expect(owner.getByTestId('edit-assignments-months')).toContainText(world.performer.name, { timeout: 20_000 });
    await expect(owner.getByTestId('transfer-owner')).toBeVisible();
    await owner.context().close();

    const performer = await signedIn(browser, world.performer);
    const list = await ok<{ items: { id: number }[] }>(await performer.request.get('/api/v1/documents?limit=50'), 'перелік виконавця');
    expect(list.items.map((d) => d.id)).toEqual([world.documentId]);
    const tables = await ok<{ sheetCode: string }[]>(
      await performer.request.get(`/api/v1/documents/${String(world.documentId)}/tables?periodKey=${String(world.periodKey)}`), 'таблиці');
    expect([...new Set(tables.map((x) => x.sheetCode))]).toEqual(['S1']);
    await performer.context().close();
  });

  test('виконавець надсилає власнику, відкликає й надсилає знову', async ({ browser }) => {
    const page = await signedIn(browser, world.performer);
    await page.goto(documentUrl());
    await openNoticeDetails(page, 'notice-executor');
    await sendToOwner(page);
    await page.getByTestId('executor-strip-recall').click();
    await expect(page.getByTestId('executor-strip-fill')).toBeVisible({ timeout: 20_000 });
    await sendToOwner(page);
    // «Мої задачі»: надіслане — окремою секцією.
    await page.getByRole('button', { name: /My tasks/ }).click();
    await expect(page.getByTestId('my-tasks-sent')).toBeVisible({ timeout: 20_000 });
    await page.context().close();
  });

  test('супервізор бачить подане й може погодити, але передач не видає', async ({ browser }) => {
    const page = await signedIn(browser, world.supervisor);
    // AC-0 (P-1201-VERIFY-LIVE): лише вбудована роль супервізора — документ без банера про право на довідники.
    await page.goto(documentUrl());
    await expect(page.locator('revo-grid revogr-header .rgHeaderCell', { hasText: 'Status' }).first()).toBeVisible({ timeout: 60_000 });
    await expect(page.getByText(/Registry\.View/)).toHaveCount(0);
    await page.goto('/');
    await page.getByRole('button', { name: /My tasks/ }).click();
    await expect(page.getByTestId('my-tasks-validation')).toBeVisible({ timeout: 30_000 });
    await page.keyboard.press('Escape');
    await openDrawer(page);
    await expect(page.getByRole('button', { name: /Assign period/ })).toHaveCount(0);
    await page.getByTestId('edit-assignments-months').getByRole('button', { name: /Actions for/ }).first().click();
    await expect(page.getByRole('menuitem', { name: 'Approve' })).toBeVisible();
    await expect(page.getByRole('menuitem', { name: 'Remove' })).toHaveCount(0);
    await page.context().close();
  });

  test('власник погоджує з «Моїх задач»; виконавець погодженого не відкликає', async ({ browser }) => {
    const owner = await signedIn(browser, world.owner);
    await owner.goto('/');
    await owner.getByRole('button', { name: /My tasks/ }).click();
    await expect(owner.getByTestId('my-tasks-validation')).toBeVisible({ timeout: 30_000 });
    await owner.keyboard.press('Escape');
    await openDrawer(owner);
    await owner.getByTestId('edit-assignments-months').getByRole('button', { name: /Actions for/ }).first().click();
    await owner.getByRole('menuitem', { name: 'Approve' }).click();
    await owner.getByRole('dialog', { name: /Approve/ }).getByRole('button', { name: /^Approve$/ }).click();
    await expect(owner.getByTestId('edit-assignments-months')).toContainText('Approved', { timeout: 20_000 });
    await owner.context().close();

    const performer = await signedIn(browser, world.performer);
    await performer.goto(documentUrl());
    await expect(performer.getByRole('heading').first()).toBeVisible({ timeout: 30_000 });
    await expect(performer.getByTestId('executor-strip-recall')).toHaveCount(0);
    await performer.context().close();
  });

  // P-1201-OWNER-REOPEN: роль власника не має Document.Reopen — повертає власність, і лише його.
  test('власник затверджує аркуш і сам повертає затверджене; виконавець не може', async ({ browser }) => {
    const owner = await signedIn(browser, world.owner);
    const api = `/api/v1/documents/${String(world.documentId)}`;
    const tables = await ok<{ sheetCode: string; sheetDefId: number }[]>(
      await owner.request.get(`${api}/tables?periodKey=${String(world.periodKey)}`), 'таблиці власника');
    const sheetDefId = tables.find((x) => x.sheetCode === 'S1')?.sheetDefId;
    const state = async (): Promise<string | undefined> =>
      (await ok<{ sheetStates: Record<string, string> }>(
        await owner.request.get(`${api}?periodKey=${String(world.periodKey)}`), 'картка')).sheetStates['S1'];
    await ok(await owner.request.post(`${api}/submit`, {
      data: { sheetDefId, periodKey: world.periodKey, acknowledgeWarnings: true },
    }), 'подання власником');
    await ok(await owner.request.post(`${api}/approve`, {
      data: { sheetDefId, periodKey: world.periodKey, approved: true, reason: null },
    }), 'затвердження власником');
    expect(await state()).toBe('Approved');

    const performer = await signedIn(browser, world.performer);
    const refused = await performer.request.post(`${api}/reopen`, {
      data: { sheetDefId, periodKey: world.periodKey, reason: 'e2e: виконавець' },
    });
    expect(refused.status(), await refused.text()).toBe(403);
    await performer.goto(documentUrl());
    await expect(performer.getByRole('heading').first()).toBeVisible({ timeout: 30_000 });
    await expect(performer.getByRole('button', { name: /Reopen for edits/i })).toHaveCount(0);
    await performer.context().close();

    await owner.goto(documentUrl());
    await owner.getByRole('button', { name: /Reopen for edits/i }).first().click({ timeout: 30_000 });
    const dialog = owner.getByRole('dialog');
    await dialog.getByRole('textbox').fill('e2e: власник виправляє затверджене');
    await dialog.getByRole('button', { name: /Reopen for edits/i }).click();
    await expect.poll(state, { timeout: 30_000 }).toBe('Draft');
    await owner.context().close();
  });

  // P-1201-DEPUTY: власника немає — заступник (роль на проєкт і на сьогодні, без гранта) сам подає, затверджує й перевідкриває.
  test('заступник подає, затверджує й повертає аркуш замість власника', async ({ browser }) => {
    const page = await signedIn(browser, world.deputy);
    const api = `/api/v1/documents/${String(world.documentId)}`;
    const card = await ok<{ actsAsDeputy?: boolean }>(
      await page.request.get(`${api}?periodKey=${String(world.periodKey)}`), 'картка заступника');
    expect(card.actsAsDeputy).toBe(true);

    await page.goto(documentUrl());
    await expect(page.getByRole('button', { name: /^Submit/ }).first()).toBeVisible({ timeout: 30_000 });

    // Роль лише на проєкт, без глобального Registry.View: запис довідника обирається, банера прав і сирих id немає.
    const head = page.locator('revo-grid revogr-header .rgHeaderCell', { hasText: 'Status' }).first();
    await expect(head).toBeVisible({ timeout: 60_000 });
    const index = String(await head.getAttribute('aria-colindex'));
    const status = page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgrow="0"][aria-colindex="${index}"]`).first();
    await status.click();
    await page.keyboard.press('Enter');
    const saved = page.waitForResponse((r) => r.request().method() === 'PATCH' && r.url().includes('/cells'), { timeout: 30_000 });
    await page.getByRole('option', { name: /E2E Running/ }).click({ timeout: 20_000 });
    await expect(status).toContainText('E2E Running', { timeout: 20_000 });
    expect((await saved).status()).toBe(200);
    await page.reload();
    await expect(status).toContainText('E2E Running', { timeout: 60_000 });
    await expect(page.getByText(/Registry\.View/)).toHaveCount(0);
    expect((await page.request.get('/api/v1/registries')).status(), 'розділ «Довідники» заступникові закритий').toBe(403);

    const tables = await ok<{ sheetCode: string; sheetDefId: number }[]>(
      await page.request.get(`${api}/tables?periodKey=${String(world.periodKey)}`), 'таблиці заступника');
    const sheetDefId = tables.find((x) => x.sheetCode === 'S1')?.sheetDefId;
    const body = { sheetDefId, periodKey: world.periodKey };
    await ok(await submitWhenRecalcDone(page.request, world.documentId, { ...body, acknowledgeWarnings: true }), 'подання заступника');
    await ok(await postWhenRecalcDone(page.request, `${api}/approve`, { ...body, approved: true, reason: null }), 'затвердження заступника');
    await page.reload();
    await page.getByRole('button', { name: /Reopen for edits/i }).first().click({ timeout: 30_000 });
    const dialog = page.getByRole('dialog');
    await dialog.getByRole('textbox').fill('e2e: заступник виправляє затверджене');
    await dialog.getByRole('button', { name: /Reopen for edits/i }).click();
    await expect(page.getByRole('button', { name: /^Submit/ }).first()).toBeVisible({ timeout: 30_000 });

    // Передач заступник не видає.
    const refused = await page.request.post(`${api}/edit-assignments`, {
      data: { slice: { sheetCode: 'S1' }, recipientUserIds: [1], isExclusive: false },
    });
    expect(refused.status()).toBe(403);
    await page.context().close();
  });

  // AC-44 (P-1130-ADMIN-ALL): адміністратор робить у чужому документі те саме, що власник, — за прапорцями сервера.
  test('адміністратор видає передачу в чужому документі, виконавець працює, адміністратор погоджує', async ({ browser }) => {
    const admin = await signedIn(browser, Admin);
    const card = await ok<{ canManageEditAccess: boolean; canReviewEditAccess: boolean; canApproveSheets: boolean }>(
      await admin.request.get(`/api/v1/documents/${String(world.documentId)}?periodKey=${String(world.periodKey)}`), 'картка адміністратора');
    expect([card.canManageEditAccess, card.canReviewEditAccess, card.canApproveSheets]).toEqual([true, true, true]);
    const { items: found } = await ok<{ items: { userId: number }[] }>(
      await admin.request.get(
        `/api/v1/documents/${String(world.documentId)}/edit-assignments/candidates?q=${encodeURIComponent(world.performer.name)}`), 'кандидат');
    await ok(await admin.request.post(`/api/v1/documents/${String(world.documentId)}/edit-assignments`, {
      data: { slice: { sheetCode: 'S2' }, recipientUserIds: found.map((f) => f.userId), isExclusive: true },
    }), 'передача адміністратора');
    await openDrawer(admin);
    await expect(admin.getByTestId('transfer-owner')).toBeVisible({ timeout: 20_000 });

    const performer = await signedIn(browser, world.performer);
    await performer.goto(documentUrl());
    await openNoticeDetails(performer, 'notice-executor');
    await sendToOwner(performer);
    await performer.context().close();

    await openDrawer(admin);
    const months = admin.getByTestId('edit-assignments-months');
    await months.getByRole('button', { name: /Actions for/ }).last().click();
    await expect(admin.getByRole('menuitem', { name: 'Remove' })).toBeVisible();
    await admin.getByRole('menuitem', { name: 'Approve' }).click();
    await admin.getByRole('dialog', { name: /Approve/ }).getByRole('button', { name: /^Approve$/ }).click();
    await expect(months.getByText('Approved')).toHaveCount(2, { timeout: 20_000 });
    await admin.context().close();
  });

  test('the owner sets a stand-in for today, who fills in and submits; approved stays closed; ending closes the document', async ({ browser }, testInfo) => {
    const picture = async (page: Page, name: string): Promise<void> => {
      for (const width of [1366, 1600]) {
        await page.setViewportSize({ width, height: width === 1366 ? 768 : 900 });
        await testInfo.attach(`stand-in-${name}-${String(width)}`, { body: await page.screenshot(), contentType: 'image/png' });
      }
    };
    const api = `/api/v1/documents/${String(world.documentId)}`;
    const owner = await signedIn(browser, world.owner);
    await owner.goto('/documents');
    await owner.getByRole('button', { name: world.owner.user, exact: true }).click();
    await owner.getByTestId('stand-in-menu').click();
    await owner.getByTestId('my-stand-ins-set').click();
    const dialog = owner.getByRole('dialog');
    await dialog.getByRole('textbox', { name: /^Stand-in/ }).fill(world.other.name);
    await dialog.getByRole('button', { name: world.other.name }).click();
    // Tomorrow by UTC: today or tomorrow in the zone of the project, whichever hour the run starts at.
    const last = new Date(Date.now() + 86_400_000).toISOString().slice(0, 10);
    const lastDay = dialog.getByRole('textbox', { name: 'Last day' });
    await lastDay.fill(last);
    await lastDay.press('Tab');
    await expect(dialog.getByTestId('stand-in-summary')).toContainText(world.other.name);
    await picture(owner, 'dialog');
    await dialog.getByTestId('stand-in-save').click();
    await expect(owner.getByTestId('stand-in-table')).toContainText(world.other.name, { timeout: 20_000 });
    await picture(owner, 'mine');
    // The whole row fits into the dialog, the last action too.
    await owner.setViewportSize({ width: 1366, height: 768 });
    await expect(owner.getByTestId('stand-in-table').getByRole('button').last()).toBeInViewport({ ratio: 1 });

    const admin = await signedIn(browser, Admin);
    await admin.goto(`/projects/${String(world.projectId)}/stand-ins`);
    await expect(admin.getByTestId('project-stand-ins')).toContainText(world.other.name, { timeout: 30_000 });
    await picture(admin, 'project');
    await admin.context().close();

    const standIn = await signedIn(browser, world.other);
    await standIn.goto(documentUrl());
    await expect(standIn.getByTestId('stand-in-document-banner')).toContainText(world.owner.name, { timeout: 30_000 });
    await expect(standIn.getByRole('button', { name: /^Submit/ }).first()).toBeVisible({ timeout: 30_000 });
    await expect(standIn.getByText('You do not have permission for this action.')).toHaveCount(0);
    await picture(standIn, 'document');
    await standIn.getByRole('button', { name: /My tasks/ }).click();
    await expect(standIn.getByTestId('my-tasks-stand-ins')).toContainText(world.owner.name, { timeout: 20_000 });
    await picture(standIn, 'tasks');

    const tables = await ok<{ sheetCode: string; sheetDefId: number }[]>(
      await standIn.request.get(`${api}/tables?periodKey=${String(world.periodKey)}`), 'tables of the stand-in');
    const body = { sheetDefId: tables.find((x) => x.sheetCode === 'S1')?.sheetDefId, periodKey: world.periodKey };
    await ok(await submitWhenRecalcDone(standIn.request, world.documentId, { ...body, acknowledgeWarnings: true }), 'submitted by the stand-in');
    await ok(await postWhenRecalcDone(owner.request, `${api}/approve`, { ...body, approved: true, reason: null }), 'approved by the owner');

    await standIn.goto(documentUrl());
    await expect(standIn.getByTestId('stand-in-approved-closed')).toContainText(world.owner.name, { timeout: 30_000 });
    await expect(standIn.getByRole('button', { name: /Reopen for edits/i })).toHaveCount(0);
    await picture(standIn, 'approved');
    expect((await standIn.request.post(`${api}/reopen`, { data: { ...body, reason: 'e2e' } })).status()).toBe(403);

    await owner.goto('/documents');
    await expect(owner.getByTestId('owner-stand-in-banner')).toBeVisible({ timeout: 30_000 });
    await picture(owner, 'owner-banner');
    await owner.getByTestId('owner-stand-in-banner').getByRole('button', { name: 'End now' }).click({ timeout: 30_000 });
    await owner.getByTestId('stand-in-end-confirm').click();
    await expect(owner.getByTestId('owner-stand-in-banner')).toHaveCount(0, { timeout: 20_000 });
    expect((await standIn.request.get(api)).status()).toBe(404);
    await standIn.context().close();
    await owner.context().close();
  });
});

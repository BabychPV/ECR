import { expect, type Browser, type APIResponse, type Page } from '@playwright/test';

/**
 * Спільні фікстури для e2e «нижній рядок під таблицею» (ui-sheet-bottom): вхід оператора і документ із кількома
 * аркушами та ШИРОКОЮ таблицею на першому — заводяться через API (як `permitBindings.spec.ts`).
 */
export const Operator = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

export async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first(), 'сторінка входу не відрендерилася').toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Operator.user);
  // ⚠ Роль, а не підпис: підпис «Password» має й кнопка-тумблер видимості (`LoginPage.tsx`).
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Operator.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

function column(ordinal: number, header: string): Record<string, unknown> {
  return {
    headerL10n: { en: header },
    ordinal,
    dataType: 'String',
    isRequired: false,
    isReadOnly: false,
    isHidden: false,
    precision: null,
    scale: null,
    defaultValue: null,
    displayFormat: null,
    lookupFilter: null,
    lookupRegistryDefId: null,
    styleId: null,
    unitId: null,
  };
}

export interface MultiSheetDocument {
  readonly documentId: number;
  readonly periodKey: number;
  /** ✎ 10.11: щоб завести ДРУГИЙ документ того самого проєкту (`addDocument`). */
  readonly projectId: number;
  readonly projectCode: string;
  readonly templateVersionId: number;
  readonly sheetDefIds: readonly number[];
}

const WindowSettings = '/api/v1/settings/project-window';

/** January is locked in the middle of March; until then only last year has locked months. */
const isBeforeFirstLock = (): boolean => {
  const today = new Date();

  return today.getUTCMonth() < 2 || (today.getUTCMonth() === 2 && today.getUTCDate() < 20);
};

async function letYearEndOpenMonths(page: Page, yearEndAutoReopen: boolean): Promise<void> {
  const { offsetDays } = await ok<{ offsetDays: number }>(await page.request.get(WindowSettings), 'settings of the project window');
  await ok(
    await page.request.put(WindowSettings, { data: { offsetDays, yearEndAutoReopen, reason: 'e2e: a locked month of last year' } }),
    'settings of the project window saved',
  );
}

/**
 * A year whose project has a locked month that may be opened again. Until the middle of March it is last year, and the end of the year must not
 * hold its months open: the test gives the setting back with `restoreYearEnd`.
 */
export async function yearWithLockedMonth(page: Page): Promise<number> {
  const year = new Date().getUTCFullYear();
  if (!isBeforeFirstLock()) return year;
  await letYearEndOpenMonths(page, false);

  return year - 1;
}

/** For `test.afterEach` of whoever uses `yearWithLockedMonth` or `rowInClosedMonth`. */
export async function restoreYearEnd({ browser }: { browser: Browser }): Promise<void> {
  if (!isBeforeFirstLock()) return;
  const context = await browser.newContext();
  try {
    const page = await context.newPage();
    await signIn(page);
    await letYearEndOpenMonths(page, true);
  } finally {
    await context.close();
  }
}

/** The first locked month of a project. */
export async function lockedMonthOf(page: Page, projectId: number): Promise<number> {
  const { periods } = await ok<{ periods: { periodKey: number; state: string }[] }>(
    await page.request.get(`/api/v1/projects/${String(projectId)}/periods`),
    'calendar of the project',
  );
  const locked = periods.find((period) => period.state === 'Closed');
  expect(locked, 'the project has no locked month').toBeDefined();

  return locked?.periodKey ?? 0;
}

/** ✎ 10.11: ще один документ того самого проєкту й версії (для порівняння двох рядків переліку). */
export async function addDocument(page: Page, from: MultiSheetDocument): Promise<number> {
  const document = await ok<{ documentId: number }>(
    await page.request.post('/api/v1/documents', {
      data: { projectId: from.projectId, sheetDefIds: from.sheetDefIds, templateVersionId: from.templateVersionId },
    }),
    'другий документ',
  );

  return document.documentId;
}

/** Документ із `sheetCount` аркушами (довгі назви — вкладки не вміщуються); перший аркуш має `wideColumns` стовпців. */
export async function createMultiSheetDocument(
  page: Page,
  sheetCount: number,
  wideColumns: number,
  documentName?: string,
  year: number = new Date().getUTCFullYear(),
): Promise<MultiSheetDocument> {
  const stamp = String(Date.now());
  const template = await ok<{ templateId: number }>(
    await page.request.post('/api/v1/templates', { data: { code: `E2EBottom${stamp}`, nameL10n: { en: `E2E bottom ${stamp}` } } }),
    'заведення шаблону',
  );
  const version = await ok<{ versionId: number }>(
    await page.request.post(`/api/v1/templates/${String(template.templateId)}/versions`, {
      data: { versionNumber: '1.0.0.0', cloneFromVersionId: null },
    }),
    'заведення версії шаблону',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  const projectCode = `E2EBottomPrj${stamp}`;

  for (let n = 1; n <= sheetCount; n += 1) {
    const code = `S${String(n)}`;
    await ok(
      await page.request.put(`${base}/sheets/${code}`, {
        data: { nameL10n: { en: `Sheet ${String(n)} with a long descriptive name` }, ordinal: n, isMandatory: true, isVisible: true, sheetGroup: null },
      }),
      `аркуш ${code}`,
    );
    const table = await ok<{ id: number }>(
      await page.request.put(`${base}/sheets/${code}/tables/T${String(n)}`, {
        data: { nameL10n: { en: `Table ${String(n)}` }, ordinal: 0, layoutKind: 'Static', rowMode: 'Dynamic', maxDynamicRows: 50 },
      }),
      `таблиця аркуша ${code}`,
    );
    const columns = n === 1 ? wideColumns : 1;
    for (let c = 1; c <= columns; c += 1) {
      await ok(
        await page.request.put(`${base}/tables/${String(table.id)}/columns/C${String(c)}`, { data: column(c - 1, `C${String(c)}`) }),
        `стовпець C${String(c)} аркуша ${code}`,
      );
    }
  }

  await ok(await page.request.post(`${base}/publish`, { data: { reason: 'e2e: документ із кількома аркушами і широкою таблицею' } }), 'публікація версії');
  const policies = await ok<{ id: number; code: string }[]>(await page.request.get('/api/v1/projects/period-policies'), 'політики періодів');
  const policy = policies.find((item) => item.code === 'ECR-Standard') ?? policies[0];
  expect(policy, 'у стенда немає жодної політики періодів').toBeDefined();
  const project = await ok<{ projectId: number }>(
    await page.request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy', // AC-35: a new project starts in owner mode; this world relies on role grants
        code: projectCode,
        nameL10n: { en: `E2E bottom project ${stamp}` },
        periodKind: 'Monthly',
        timeZoneId: 'UTC',
        templateVersionId: version.versionId,
        periodPolicyId: policy?.id,
        year,
      },
    }),
    'проєкт',
  );
  await ok(await page.request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'активація проєкту');
  const structure = await ok<{ sheets: { id: number }[] }>(await page.request.get(`${base}/structure`), 'структура версії');
  const document = await ok<{ documentId: number }>(
    await page.request.post('/api/v1/documents', {
      data: {
        projectId: project.projectId,
        sheetDefIds: structure.sheets.map((sheet) => sheet.id),
        templateVersionId: version.versionId,
        ...(documentName === undefined ? {} : { name: { en: documentName } }),
      },
    }),
    'документ',
  );
  const calendar = await ok<{ periods: { periodKey: number; state: string }[] }>(
    await page.request.get(`/api/v1/projects/${String(project.projectId)}/periods`),
    'календар проєкту',
  );
  const period = calendar.periods.find((item) => item.state === 'Open') ?? calendar.periods[0];
  expect(period, 'у проєкту немає періодів').toBeDefined();

  return {
    documentId: document.documentId,
    periodKey: period?.periodKey ?? 0,
    projectId: project.projectId,
    projectCode,
    templateVersionId: version.versionId,
    sheetDefIds: structure.sheets.map((sheet) => sheet.id),
  };
}

/** A document with a row in a locked month: the month is opened for it, the row is written, the month is locked again. */
export async function rowInClosedMonth(page: Page): Promise<{ documentId: number; periodKey: number; rowKey: string }> {
  const { documentId, projectId } = await createMultiSheetDocument(page, 1, 1, undefined, await yearWithLockedMonth(page));
  const periodKey = await lockedMonthOf(page, projectId);

  // Місяць — тимчасово відкритий лише для цього документа: рядок і значення в ньому.
  await ok(
    await page.request.post(`/api/v1/documents/${String(documentId)}/period-reopen`, {
      data: { periodKey, reason: 'e2e locked rows: arrange a row in a locked month', openUntil: null },
    }),
    'тимчасове відкриття місяця',
  );
  const tables = await ok<{ tableInstanceId: number }[]>(
    await page.request.get(`/api/v1/documents/${String(documentId)}/tables?periodKey=${String(periodKey)}`),
    'таблиці документа',
  );
  const tableInstanceId = tables[0]?.tableInstanceId ?? 0;
  await ok(
    await page.request.post(`/api/v1/documents/${String(documentId)}/rows`, { data: { tableInstanceId, rowKey: null } }),
    'рядок',
  );
  const slice = await ok<{ rows: { rowKey: string; rowVersion: string }[] }>(
    await page.request.get(`/api/v1/documents/${String(documentId)}/tables/${String(tableInstanceId)}`),
    'зріз',
  );
  const row = slice.rows[0];
  expect(row, 'рядок не з’явився у зрізі').toBeDefined();
  await ok(
    await page.request.patch(`/api/v1/documents/${String(documentId)}/cells`, {
      data: {
        tableInstanceId,
        periodKey,
        origin: 'UserEdit',
        rows: [{ rowKey: row?.rowKey ?? '', baseVersion: row?.rowVersion ?? '', cells: [{ columnCode: 'C1', value: 'e2e', isEmpty: false }] }],
      },
    }),
    'значення рядка',
  );
  // Виняток закрито — місяць знову закритий, рядок у ньому лишається.
  await ok(
    await page.request.delete(`/api/v1/documents/${String(documentId)}/period-reopen?periodKey=${String(periodKey)}`),
    'закриття винятку',
  );

  return { documentId, periodKey, rowKey: row?.rowKey ?? '' };
}

import { expect, test, type APIResponse, type Page } from '@playwright/test';
import { waitCalcIdle } from './calcIdle';
import { signIn } from './multiSheet';

/**
 * `SHEETNAME()` на живому стенді (`tools/e2e-stand.ps1 -Grep "SHEETNAME:"`, workflow `e2e-stand`).
 *
 * Сценарій: шаблон з копійованим аркушем і колонкою-формулою `SHEETNAME()` -> документ -> копія аркуша з рядком ->
 * перейменування групи «E2E vessel» -> на копії формула дає «E2E vessel 2» (оригінал «E2E vessel 1») ->
 * перейменування «E2E contract» -> «E2E contract 2». Значення пише фонова задача перерахунку, яку ставить
 * перейменування (`DocumentSheetCopyHandler`), тож тест чекає зрізу (обох екземплярів), а не відповіді PUT: задачі
 * документа йдуть по черзі під його блокуванням (по одній на період), і оригінал може дійти пізніше за копію.
 * Третій кадр — автодоповнення `SHEETNAME` у редакторі виразів шаблону.
 *
 * ⛔ Без стенда файл ПАДАЄ (вхід/запити до API), а не пропускається (honesty-guard).
 */
test.describe.configure({ timeout: 600_000 });

const SheetCode = 'VESSELS';
const Shots = process.env['ECR_E2E_SHEETNAME_SHOTS'];

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

function column(ordinal: number, header: string, dataType: string): Record<string, unknown> {
  return {
    headerL10n: { en: header },
    ordinal,
    dataType,
    isRequired: false,
    isReadOnly: dataType === 'Formula',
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

interface Arranged {
  documentId: number;
  periodKey: number;
  sheetDefId: number;
}

interface TableRef {
  tableInstanceId: number;
  sheetDefId: number;
  sheetCopyId?: number | null;
}

interface Slice {
  rows: { cells: Record<string, unknown> }[];
}

/** Шаблон: копійований аркуш, динамічна таблиця, колонка вводу і колонка-формула `SHEETNAME()`. */
async function arrange(page: Page): Promise<Arranged> {
  const stamp = String(Date.now());
  const template = await ok<{ templateId: number }>(
    await page.request.post('/api/v1/templates', { data: { code: `E2ESn${stamp}`, nameL10n: { en: `E2E sheet name ${stamp}` } } }),
    'шаблон',
  );
  const version = await ok<{ versionId: number }>(
    await page.request.post(`/api/v1/templates/${String(template.templateId)}/versions`, {
      data: { versionNumber: '1.0.0.0', cloneFromVersionId: null },
    }),
    'версія шаблону',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(
    await page.request.put(`${base}/sheets/${SheetCode}`, {
      data: { nameL10n: { en: 'Vessel' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null, isCopyable: true },
    }),
    'копійований аркуш',
  );
  const table = await ok<{ id: number }>(
    await page.request.put(`${base}/sheets/${SheetCode}/tables/T1`, {
      data: { nameL10n: { en: 'Readings' }, ordinal: 0, layoutKind: 'Static', rowMode: 'Dynamic', maxDynamicRows: 50 },
    }),
    'таблиця',
  );
  await ok(await page.request.put(`${base}/tables/${String(table.id)}/columns/NOTE`, { data: column(0, 'Note', 'String') }), 'колонка NOTE');
  await ok(await page.request.put(`${base}/tables/${String(table.id)}/columns/SHEET`, { data: column(1, 'Sheet', 'Formula') }), 'колонка SHEET');

  const draft = await ok<{ sheets: { id: number; tables: { columns: { id: number; code: string }[] }[] }[] }>(
    await page.request.get(`${base}/structure`),
    'структура чернетки',
  );
  const sheetColumn = draft.sheets[0]?.tables[0]?.columns.find((candidate) => candidate.code === 'SHEET')?.id ?? 0;
  await ok(
    await page.request.put(`${base}/tables/${String(table.id)}/formulas/column/${String(sheetColumn)}`, {
      data: { dialect: 'Template', expression: 'SHEETNAME()' },
    }),
    'формула SHEETNAME()',
  );
  await ok(await page.request.post(`${base}/publish`, { data: { reason: 'e2e: SHEETNAME()' } }), 'публікація');

  const policies = await ok<{ id: number; code: string }[]>(await page.request.get('/api/v1/projects/period-policies'), 'політики');
  const policy = policies.find((item) => item.code === 'ECR-Standard') ?? policies[0];
  const project = await ok<{ projectId: number }>(
    await page.request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy', // AC-35: a new project starts in owner mode; this world relies on role grants
        code: `E2ESnPrj${stamp}`,
        nameL10n: { en: `E2E sheet name ${stamp}` },
        periodKind: 'Monthly',
        timeZoneId: 'UTC',
        templateVersionId: version.versionId,
        periodPolicyId: policy?.id,
        year: new Date().getUTCFullYear(),
      },
    }),
    'проєкт',
  );
  await ok(await page.request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'активація проєкту');
  const sheetDefId = (await ok<{ sheets: { id: number }[] }>(await page.request.get(`${base}/structure`), 'структура')).sheets[0]?.id ?? 0;
  const document = await ok<{ documentId: number }>(
    await page.request.post('/api/v1/documents', {
      data: { projectId: project.projectId, sheetDefIds: [sheetDefId], templateVersionId: version.versionId },
    }),
    'документ',
  );
  const calendar = await ok<{ periods: { periodKey: number; state: string }[] }>(
    await page.request.get(`/api/v1/projects/${String(project.projectId)}/periods`),
    'календар',
  );
  const periodKey = (calendar.periods.find((item) => item.state === 'Open') ?? calendar.periods[0])?.periodKey ?? 0;

  return { documentId: document.documentId, periodKey, sheetDefId };
}

/** Живі (Queued/Running) фонові задачі проєкту — `GET /api/v1/jobs?projectId=…&state=…` (та сама черга, що читають ворота F5). */
async function liveJobs(page: Page, projectId: number): Promise<{ jobCode: string; state: string }[]> {
  const live: { jobCode: string; state: string }[] = [];
  for (const state of ['Queued', 'Running']) {
    live.push(
      ...(await ok<{ jobCode: string; state: string }[]>(
        await page.request.get(`/api/v1/jobs?projectId=${String(projectId)}&state=${state}&limit=50`),
        `задачі проєкту (${state})`,
      )),
    );
  }

  return live;
}

/** Чекає, доки в проєкті не лишиться живих задач (без фіксованих пауз). */
async function settled(page: Page, projectId: number): Promise<void> {
  await expect
    .poll(async () => (await liveJobs(page, projectId)).map((job) => `${job.jobCode}:${job.state}`), {
      timeout: 180_000,
      intervals: [500, 1_000, 2_000, 5_000],
    })
    .toEqual([]);
}

async function tables(page: Page, doc: Arranged): Promise<TableRef[]> {
  return ok<TableRef[]>(
    await page.request.get(`/api/v1/documents/${String(doc.documentId)}/tables?periodKey=${String(doc.periodKey)}`),
    'таблиці документа',
  );
}

/** Значення колонки SHEET у першому рядку екземпляра — коли фонова задача його вже записала. */
async function sheetValue(page: Page, doc: Arranged, tableInstanceId: number): Promise<unknown> {
  const slice = await ok<Slice>(
    await page.request.get(`/api/v1/documents/${String(doc.documentId)}/tables/${String(tableInstanceId)}`),
    'зріз',
  );

  return slice.rows[0]?.cells['SHEET'] ?? null;
}

async function rename(page: Page, doc: Arranged, name: string): Promise<void> {
  await ok(
    await page.request.put(`/api/v1/documents/${String(doc.documentId)}/sheets/${String(doc.sheetDefId)}/name`, {
      data: { nameL10n: { en: name } },
    }),
    `перейменування «${name}»`,
  );
}

async function shot(page: Page, name: string): Promise<void> {
  await page.screenshot({ path: test.info().outputPath(`${name}.png`), fullPage: false });
  if (Shots !== undefined && Shots !== '') {
    await page.screenshot({ path: `${Shots}/${name}.png`, fullPage: false });
  }
}

test('SHEETNAME: copy marker — подана копія після перерахунку показує «Recalculated after submission»', async ({ page }) => {
  // F13 p218 #788: сервер позначав копію («VESSELS#id»), а сторінка шукала позначку за голим кодом — банер копії мовчав.
  // ⛔ Падіння 20–21.11 (CI 44831495997, 44894378582): позначка — лише за ЗМІНУ числа поданого аркуша після подання (B79).
  // Доти тест подавав копію одразу після POST rows і чекав, що SHEETNAME() нового рядка порахує вже «Перерахувати».
  // Задача формул нового рядка й перерахунок першого відкриття копії йдуть у фоні й часто встигали записати «Vessel 2»
  // ДО подання — тоді перерахунок після подання нічого не змінював, і позначки законно не було (180 с очікування марно).
  // Тепер детерміновано: подається вже пораховане «Vessel 2», а після подання перейменування групи змінює SHEETNAME()
  // поданої копії — перерахунок (його ставить перейменування; «Перерахувати» витісняє його й рахує те саме) змінює число.
  await signIn(page);
  const doc = await arrange(page);

  await tables(page, doc);
  const copy = await ok<{ sheetCopyId: number }>(
    await page.request.post(`/api/v1/documents/${String(doc.documentId)}/sheets/${String(doc.sheetDefId)}/copies`),
    'копія аркуша',
  );
  const copyTable = (await tables(page, doc)).find((table) => table.sheetCopyId === copy.sheetCopyId);
  expect(copyTable, 'у відповіді немає таблиці копії').toBeDefined();
  await ok(
    await page.request.post(`/api/v1/documents/${String(doc.documentId)}/rows`, {
      data: { tableInstanceId: copyTable?.tableInstanceId ?? 0, rowKey: null },
    }),
    'рядок копії',
  );
  await expect
    .poll(() => sheetValue(page, doc, copyTable?.tableInstanceId ?? 0), { timeout: 180_000, intervals: [1_000, 2_000, 5_000] })
    .toBe('Vessel 2');
  // ✎ b48 (флейк 422 ECR-SUB-4221): «Vessel 2» уже записано, але тихий автоперерахунок після створення рядка ще живий —
  // сервер відмовляє подання, доки він не завершиться. Чекаємо стан сервера, а не вгадуємо паузу.
  await waitCalcIdle(page.request, doc.documentId, doc.periodKey);

  await ok(
    await page.request.post(`/api/v1/documents/${String(doc.documentId)}/submit`, {
      data: { sheetDefId: doc.sheetDefId, periodKey: doc.periodKey, acknowledgeWarnings: true, sheetCopyId: copy.sheetCopyId },
    }),
    'подання копії',
  );
  await rename(page, doc, 'E2E resubmitted');
  await ok(
    await page.request.post(`/api/v1/documents/${String(doc.documentId)}/recalculate`, { data: { periodKey: doc.periodKey } }),
    'ручний перерахунок',
  );

  const copyKey = `${SheetCode}#${String(copy.sheetCopyId)}`;
  await expect
    .poll(
      async () => {
        const summary = await ok<{ sheets?: { code: string; recalculatedAfterSubmission?: boolean }[] }>(
          await page.request.get(`/api/v1/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}`),
          'картка документа',
        );
        return summary.sheets?.find((s) => s.code === copyKey)?.recalculatedAfterSubmission ?? false;
      },
      { timeout: 180_000, intervals: [1_000, 2_000, 5_000] },
    )
    .toBe(true);
  await expect
    .poll(() => sheetValue(page, doc, copyTable?.tableInstanceId ?? 0), { timeout: 60_000, intervals: [1_000, 2_000, 5_000] })
    .toBe('E2E resubmitted 2');

  await page.goto(
    `/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}&sheet=${SheetCode}~${String(copy.sheetCopyId)}`,
  );
  await expect(page.locator('[data-recalculated-after-submission]')).toBeVisible({ timeout: 60_000 });
  await shot(page, '04-submitted-copy-recalculated-marker');
});

test('SHEETNAME: копія аркуша показує «<Назва> 2» і оновлюється після перейменування групи', async ({ page }) => {
  await signIn(page);
  const doc = await arrange(page);

  const before = await tables(page, doc);
  const original = before[0];
  expect(original, 'у документа немає таблиць').toBeDefined();
  const copy = await ok<{ sheetCopyId: number; ordinal: number }>(
    await page.request.post(`/api/v1/documents/${String(doc.documentId)}/sheets/${String(doc.sheetDefId)}/copies`),
    'копія аркуша',
  );
  expect(copy.ordinal).toBe(2);

  const after = await tables(page, doc);
  const copyTable = after.find((table) => table.sheetCopyId === copy.sheetCopyId);
  expect(copyTable, 'у відповіді немає таблиці копії').toBeDefined();

  for (const instance of [original?.tableInstanceId ?? 0, copyTable?.tableInstanceId ?? 0]) {
    await ok(
      await page.request.post(`/api/v1/documents/${String(doc.documentId)}/rows`, { data: { tableInstanceId: instance, rowKey: null } }),
      'рядок',
    );
  }

  // Перейменування ставить перерахунок формул аркуша — значення пише фонова задача.
  await rename(page, doc, 'E2E vessel');
  await expect
    .poll(() => sheetValue(page, doc, copyTable?.tableInstanceId ?? 0), { timeout: 180_000, intervals: [1_000, 2_000, 5_000] })
    .toBe('E2E vessel 2');
  await expect
    .poll(() => sheetValue(page, doc, original?.tableInstanceId ?? 0), { timeout: 180_000, intervals: [1_000, 2_000, 5_000] })
    .toBe('E2E vessel 1');

  await page.goto(
    `/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}&sheet=${SheetCode}~${String(copy.sheetCopyId)}`,
  );
  const copyTab = page.getByRole('tab', { name: /E2E vessel 2/ });
  await expect(copyTab).toHaveAttribute('aria-selected', 'true', { timeout: 60_000 });
  // Значення в сітці (комірка-формула «ƒ …»), а не лише назва вкладки.
  await expect(page.getByRole('gridcell', { name: /E2E vessel 2/ })).toBeVisible({ timeout: 60_000 });
  await shot(page, '01-copy-sheetname-vessel-2');

  await rename(page, doc, 'E2E contract');
  await expect
    .poll(() => sheetValue(page, doc, copyTable?.tableInstanceId ?? 0), { timeout: 180_000, intervals: [1_000, 2_000, 5_000] })
    .toBe('E2E contract 2');
  await expect
    .poll(() => sheetValue(page, doc, original?.tableInstanceId ?? 0), { timeout: 180_000, intervals: [1_000, 2_000, 5_000] })
    .toBe('E2E contract 1');

  await page.reload();
  await expect(page.getByRole('tab', { name: /E2E contract 2/ })).toHaveAttribute('aria-selected', 'true', { timeout: 60_000 });
  await expect(page.getByRole('gridcell', { name: /E2E contract 2/ })).toBeVisible({ timeout: 60_000 });
  await shot(page, '02-copy-sheetname-after-rename');
});

test('SHEETNAME: debt-1109b — новий рядок у копії отримує «Vessel 2» без ручного перерахунку', async ({ page }) => {
  await signIn(page);
  const doc = await arrange(page);

  await tables(page, doc);
  const copy = await ok<{ sheetCopyId: number }>(
    await page.request.post(`/api/v1/documents/${String(doc.documentId)}/sheets/${String(doc.sheetDefId)}/copies`),
    'копія аркуша',
  );
  const copyTable = (await tables(page, doc)).find((table) => table.sheetCopyId === copy.sheetCopyId);
  expect(copyTable, 'у відповіді немає таблиці копії').toBeDefined();

  // Рядок — кнопкою сітки на вкладці копії (той самий POST rows, що й у людини).
  await page.goto(
    `/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}&sheet=${SheetCode}~${String(copy.sheetCopyId)}`,
  );
  const created = page.waitForResponse(
    (response) => response.url().endsWith(`/api/v1/documents/${String(doc.documentId)}/rows`) && response.request().method() === 'POST',
  );
  await page.getByRole('button', { name: /^(Add row|Добавить строку|Жол қосу)$/ }).first().click({ timeout: 60_000 });
  const body = (await (await created).json()) as { recalculationJobId?: string | null };
  expect(body.recalculationJobId, 'POST rows без задачі формул SHEETNAME').toBeTruthy();

  // Без перейменування й без «Recalculate»: значення пише задача формул нового рядка, сітка оновлюється сама.
  await expect
    .poll(() => sheetValue(page, doc, copyTable?.tableInstanceId ?? 0), { timeout: 180_000, intervals: [1_000, 2_000, 5_000] })
    .toBe('Vessel 2');
  await expect(page.getByRole('gridcell', { name: /Vessel 2/ })).toBeVisible({ timeout: 60_000 });
  await shot(page, '05-debt-b-new-row-in-copy-sheetname');
});

test('SHEETNAME: debt-1109b — перерахунок проєкту називає затверджену копію «Vessel 2» і веде на її вкладку', async ({ page }) => {
  await signIn(page);
  const doc = await arrange(page);
  const id = String(doc.documentId);
  const period = String(doc.periodKey);

  await tables(page, doc);
  const copy = await ok<{ sheetCopyId: number }>(
    await page.request.post(`/api/v1/documents/${id}/sheets/${String(doc.sheetDefId)}/copies`),
    'копія аркуша',
  );
  await tables(page, doc);
  const card = await ok<{ projectId: number }>(await page.request.get(`/api/v1/documents/${id}?periodKey=${period}`), 'картка');

  // ✎ F5 (D-567, огляд b11-2 (A)): поки жива задача перерахунку чи формул документа (тут — SHEETNAME() копії), подання
  // відмовляє 422 `sourceCascadePending`. Чекаємо, доки в черзі проєкту (лише цей документ) не лишиться Queued/Running.
  await settled(page, card.projectId);
  await waitCalcIdle(page.request, doc.documentId, doc.periodKey);
  // ⚠ Тихий автоперерахунок після правок (Q2, doc-ux-server) ставиться з відкладенням ~20 с, тож «черга порожня» ще не
  // означає «перераховано»: ворота `ownRecalculationPending` свідомо відмовляють поданню, поки власний перерахунок живий.
  // Чекаємо його кінця повтором (той самий прийом, що `sheetLogLive.spec.ts`), а не гонимося з воротами.
  const submitCopy = () =>
    page.request.post(`/api/v1/documents/${id}/submit`, {
      data: { sheetDefId: doc.sheetDefId, periodKey: doc.periodKey, acknowledgeWarnings: true, sheetCopyId: copy.sheetCopyId },
    });
  let submitted = await submitCopy();
  for (let attempt = 0; attempt < 60 && submitted.status() === 422; attempt += 1) {
    if (!(await submitted.text()).includes('ownRecalculationPending')) break;
    await new Promise((resolve) => setTimeout(resolve, 2_000));
    submitted = await submitCopy();
  }
  await ok(submitted, 'подання копії');
  await settled(page, card.projectId);
  await ok(
    await page.request.post(`/api/v1/documents/${id}/approve`, {
      data: { sheetDefId: doc.sheetDefId, periodKey: doc.periodKey, approved: true, reason: null, sheetCopyId: copy.sheetCopyId },
    }),
    'затвердження копії',
  );

  await page.goto(`/?projectId=${String(card.projectId)}`);
  await page.getByRole('button', { name: /^(Recalculate|Пересчитать|Қайта есептеу)$/ }).first().click();
  await page.getByRole('dialog').getByRole('button', { name: /^(Recalculate|Пересчитать|Қайта есептеу)$/ }).click();

  const skipped = page.locator('[data-recalc-skipped]');
  await expect(skipped, 'перелік пропущених аркушів не з’явився').toBeVisible({ timeout: 180_000 });
  await skipped.locator('summary').click();
  const link = skipped.locator('[data-recalc-skipped-link]', { hasText: 'Vessel 2' });
  await expect(link).toHaveCount(1);
  await expect(link).toHaveAttribute('href', new RegExp(`sheet=${SheetCode}(~|%7E)${String(copy.sheetCopyId)}`));
  await shot(page, '06-debt-b-skipped-approved-copy');
});

test('SHEETNAME: редактор виразів пропонує функцію в автодоповненні', async ({ page }) => {
  test.slow();
  await signIn(page);
  await page.goto('/admin/expressions');

  const editor = page.locator('.monaco-editor').first();
  await expect(editor).toBeVisible({ timeout: 60_000 });
  await editor.click();
  await page.keyboard.type('SHEE', { delay: 20 });
  await page.keyboard.press('Control+Space');

  const suggestions = page.locator('.suggest-widget .monaco-list-row');
  await expect(suggestions.filter({ hasText: 'SHEETNAME' }).first()).toBeVisible({ timeout: 30_000 });
  await shot(page, '03-editor-autocomplete-sheetname');

  // Підстановка: «SHEETNAME()» з курсором після дужок — вираз одразу валідний і текстовий.
  await page.keyboard.press('Enter');
  await expect(page.getByText(/No findings/i)).toBeVisible({ timeout: 30_000 });
  await expect(page.getByText(/Result type: Text/i)).toBeVisible();
});

import { randomBytes } from 'node:crypto';
import { expect, type APIRequestContext, type APIResponse, type Browser, type Page } from '@playwright/test';

/**
 * Спільна фікстура e2e «бракує входів формул» (AN-180, B30): МІСЯЧНИЙ проєкт (PerPeriodInstance, як HSE400), документ із двома
 * рядками «Gas» (другий без обов'язкового входу A), опублікована методологія з правилом і прив'язкою, перерахунок.
 * Користуються calculationMissingInputs.spec.ts і missingInputsSubmittedMonth.spec.ts; сам файл тестів не містить.
 */
export const TableCalc = 'TCALC';

export async function ok<T>(response: APIResponse, what: string): Promise<T> {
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

/** ⚠ Роль стенда `E2EAdmin` не має `Calculation.EditRule` — свій тимчасовий методолог (як у `calculationIssues.spec.ts`). */
/** Унікальний на ВИКЛИК суфікс: модуль імпортують кілька specs в одному worker, тож стемп на рівні модуля давав 409 «already exists». */
function uniqueStamp(): string {
  return `${Date.now().toString(36)}${randomBytes(3).toString('hex')}`.toUpperCase().slice(-9);
}

let EditorRole = `E2EMI${uniqueStamp()}`;
/** ⚠ Перезаписується в `createEditor` (нове ім'я на кожен виклик); читати лише після нього. */
export const Editor = {
  userName: `e2e-mi-${uniqueStamp().toLowerCase()}`,
  issued: 'E2E-Meth0d-2026!',
  password: 'E2E-Meth0d-Work-2026!',
};
const EditorPermissions = ['Calculation.View', 'Calculation.EditFormula', 'Calculation.EditRule', 'Calculation.ManageRequiredInputs', 'Calculation.Publish'];

export async function editorContext(browser: Browser, password: string): Promise<{ request: APIRequestContext; close: () => Promise<void> }> {
  const context = await browser.newContext();
  const login = await context.request.post('/api/v1/login/local', { data: { userName: Editor.userName, password } });
  expect(login.ok(), `вхід методолога: ${String(login.status())} ${await login.text()}`).toBe(true);

  return { request: context.request, close: () => context.close() };
}

export async function createEditor(page: Page, browser: Browser): Promise<{ roleId: number; userId: number }> {
  const stamp = uniqueStamp();
  EditorRole = `E2EMI${stamp}`;
  Editor.userName = `e2e-mi-${stamp.toLowerCase()}`;
  const role = await ok<{ roleId: number }>(
    await page.request.post('/api/v1/roles', {
      data: { code: EditorRole, nameL10n: { en: 'E2E missing inputs editor' }, permissionCodes: EditorPermissions },
    }),
    'роль методолога',
  );
  const user = await ok<{ userId: number }>(
    await page.request.post('/api/v1/users', {
      data: {
        userName: Editor.userName,
        provider: 'Local',
        sid: null,
        displayName: 'E2E missing inputs editor',
        initialPassword: Editor.issued,
        roleCodes: [EditorRole],
      },
    }),
    'користувач-методолог',
  );
  const first = await editorContext(browser, Editor.issued);
  try {
    await ok(
      await first.request.post('/api/v1/auth/change-password', { data: { currentPassword: Editor.issued, newPassword: Editor.password } }),
      'пароль методолога',
    );
  } finally {
    await first.close();
  }

  return { roleId: role.roleId, userId: user.userId };
}

export interface IssuesResponse {
  items: {
    tableCode: string;
    rowNumber: number;
    rowKey: string;
    kind: string;
    methodologyCode: string | null;
    ruleCode?: string | null;
    columns?: { code: string; nameL10n?: { values?: Record<string, string> | null } }[] | null;
  }[];
}

export interface Arranged {
  documentId: number;
  periodKey: number;
  sheetDefId: number;
  methodologyCode: string;
  emptyRowKey: string;
}

/** Шаблон, документ, два рядки «Gas» (другий без A), опублікована методологія з правилом і прив'язкою. `secondInput`: A of the second row, when the document must lack no input. */
export async function arrange(page: Page, editor: APIRequestContext, secondInput?: string): Promise<Arranged> {
  const stamp = `${String(Date.now())}${randomBytes(2).toString('hex')}`;

  // 1. Шаблон: аркуш S1 з таблицею TCALC.
  const template = await ok<{ templateId: number }>(
    await page.request.post('/api/v1/templates', { data: { code: `E2EMi${stamp}`, nameL10n: { en: `E2E missing inputs ${stamp}` } } }),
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
    await page.request.put(`${base}/sheets/S1`, {
      data: { nameL10n: { en: 'Sheet 1' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null },
    }),
    'аркуш',
  );
  const calc = await ok<{ id: number }>(
    await page.request.put(`${base}/sheets/S1/tables/${TableCalc}`, {
      data: { nameL10n: { en: 'Calculated table' }, ordinal: 0, layoutKind: 'PerPeriodInstance', rowMode: 'Dynamic', maxDynamicRows: null },
    }),
    'таблиця з методологією',
  );
  for (const [index, [code, dataType]] of (
    [
      ['A', 'Decimal'],
      ['KIND', 'String'],
      // ⛔ Приймач виходу методології — тип Calculated (ECR-TMPL-4227).
      ['OUT', 'Calculated'],
    ] as const
  ).entries()) {
    await ok(
      await page.request.put(`${base}/tables/${String(calc.id)}/columns/${code}`, { data: column(index, code, dataType) }),
      `колонка ${code}`,
    );
  }
  const draft = await ok<{ sheets: { tables: { id: number; columns: { id: number; code: string }[] }[] }[] }>(
    await page.request.get(`${base}/structure`),
    'структура чернетки',
  );
  const calcColumns = draft.sheets[0]?.tables.find((table) => table.id === calc.id)?.columns ?? [];
  const columnId = (code: string): number => {
    const id = calcColumns.find((candidate) => candidate.code === code)?.id;
    expect(id, `колонка ${code} у структурі`).toBeDefined();

    return id ?? 0;
  };
  await ok(await page.request.post(`${base}/publish`, { data: { reason: 'e2e: AN-180 рядок без входів' } }), 'публікація шаблону');

  // 2. Проєкт і документ.
  const policies = await ok<{ id: number; code: string }[]>(await page.request.get('/api/v1/projects/period-policies'), 'політики періодів');
  const policy = policies.find((item) => item.code === 'ECR-Standard') ?? policies[0];
  expect(policy, 'у стенда немає жодної політики періодів').toBeDefined();
  const project = await ok<{ projectId: number }>(
    await page.request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy', // AC-35: a new project starts in owner mode; this world relies on role grants
        code: `E2EMiPrj${stamp}`,
        nameL10n: { en: `E2E missing inputs ${stamp}` },
        periodKind: 'Monthly',
        timeZoneId: 'UTC',
        templateVersionId: version.versionId,
        periodPolicyId: policy?.id,
        // January has one open month, and two are needed; last year is held open until the end of March.
        year: new Date().getUTCMonth() === 0 ? new Date().getUTCFullYear() - 1 : new Date().getUTCFullYear(),
      },
    }),
    'проєкт',
  );
  await ok(await page.request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'активація проєкту');
  const structure = await ok<{ sheets: { id: number }[] }>(await page.request.get(`${base}/structure`), 'структура версії');
  const document = await ok<{ documentId: number }>(
    await page.request.post('/api/v1/documents', {
      data: { projectId: project.projectId, sheetDefIds: structure.sheets.map((sheet) => sheet.id), templateVersionId: version.versionId },
    }),
    'документ',
  );
  const calendar = await ok<{ periods: { periodKey: number; state: string }[] }>(
    await page.request.get(`/api/v1/projects/${String(project.projectId)}/periods`),
    'календар проєкту',
  );
  const periodKey = (calendar.periods.find((item) => item.state === 'Open') ?? calendar.periods[0])?.periodKey ?? 0;
  expect(periodKey, 'у проєкту немає періодів').toBeGreaterThan(0);

  const documentUrl = `/api/v1/documents/${String(document.documentId)}`;
  const tables = await ok<{ tableInstanceId: number; tableCode: string }[]>(
    await page.request.get(`${documentUrl}/tables?periodKey=${String(periodKey)}`),
    'таблиці документа',
  );
  const tableInstanceId = tables.find((table) => table.tableCode === TableCalc)?.tableInstanceId ?? 0;
  expect(tableInstanceId, `екземпляр таблиці ${TableCalc}`).toBeGreaterThan(0);

  // 3. Два рядки «Gas»: перший з A = 4 (порахується), другий без A (правило закриє, входу немає).
  for (const n of [1, 2]) {
    await ok(await page.request.post(`${documentUrl}/rows`, { data: { tableInstanceId, rowKey: null } }), `рядок ${String(n)}`);
  }
  const slice = await ok<{ rows: { rowKey: string; rowVersion: string }[] }>(
    await page.request.get(`${documentUrl}/tables/${String(tableInstanceId)}`),
    'зріз таблиці',
  );
  expect(slice.rows, 'у таблиці мають бути два рядки').toHaveLength(2);
  const [filled, empty] = slice.rows;
  expect(filled).toBeDefined();
  expect(empty).toBeDefined();
  await ok(
    await page.request.patch(`${documentUrl}/cells`, {
      data: {
        tableInstanceId,
        periodKey,
        origin: 'UserEdit',
        rows: [
          { rowKey: filled?.rowKey, baseVersion: filled?.rowVersion, cells: [{ columnCode: 'KIND', value: 'Gas', isEmpty: false }, { columnCode: 'A', value: '4', isEmpty: false }] },
          { rowKey: empty?.rowKey, baseVersion: empty?.rowVersion, cells: [{ columnCode: 'KIND', value: 'Gas', isEmpty: false }, ...(secondInput === undefined ? [] : [{ columnCode: 'A', value: secondInput, isEmpty: false }])] },
        ],
      },
    }),
    'значення рядків',
  );

  // 4. Методологія-скрипт: вихід EMISSION = A × 2 лише для KIND = Gas, золотий тест, прив'язка до OUT, публікація.
  const methodologyCode = `E2EMI_${stamp}`;
  const methodology = await ok<{ id: number }>(
    await editor.post('/api/v1/methodologies', {
      data: { code: methodologyCode, group: null, kind: 'DataDriven', nameL10n: { en: `E2E missing inputs ${stamp}` } },
    }),
    'методологія',
  );
  const draftVersion = await ok<{ id: number }>(
    await editor.post(`/api/v1/methodologies/${String(methodology.id)}/versions`, {
      data: { versionNumber: '1.0', copyFromVersionId: null, level: 'Configuration', engine: 'Script' },
    }),
    'чернетка методології',
  );
  const mBase = `/api/v1/methodologies/${String(methodology.id)}`;
  const vBase = `${mBase}/versions/${String(draftVersion.id)}`;
  // ✎ 17.12 (integ-ms-formulas-api-retire): методологія — скриптом (формульного авторингу немає); `where` за KIND —
  // те саме, що правило ONLY_GAS: рядок Coal не охоплено -> NoMatchingRule.
  const script = await ok<{ diagnostics: unknown[] }>(
    await editor.put(`${vBase}/script`, {
      data: { text: `rows from E2EMi${stamp}.${TableCalc} where row.KIND == "Gas";\noutput EMISSION : t = row.A * 2;` },
    }),
    'скрипт методології',
  );
  expect(script.diagnostics, 'діагностики скрипта').toEqual([]);
  // ✎ integ-ms-script-rules: умова `where` скрипта тепер дає правило (як ONLY_GAS), а A, прочитане на кожному шляху до
  // виходу, — виведену вимогу Block для рядків Gas. Фікстура відтворює формульну: до перерахунку A не обов'язкове
  // (виняток методолога Optional), незаповнене A ловить сам розрахунок — проблема MissingInputs із правилом-умовою.
  await ok(
    await editor.put(`${vBase}/required-inputs/${String(columnId('A'))}`, { data: { severity: 'Optional' } }),
    'вимога A — Optional',
  );
  await ok(
    await editor.put(`${vBase}/tests/GOLDEN`, {
      data: {
        inputJson: JSON.stringify({
          documentId: document.documentId,
          tableInstanceId,
          periodKey: { value: periodKey },
          sourceRowKey: filled?.rowKey,
          arguments: [{ argumentCode: 'A', value: 4, valueString: null, unitId: null }],
        }),
        expectedJson: '{"EMISSION":8}',
        tolerance: 0.0001,
      },
    }),
    'золотий тест',
  );
  await ok(
    await editor.put(`${mBase}/bindings/${String(columnId('OUT'))}/EMISSION`, { data: { matchJson: '{}', isActive: true } }),
    'прив’язка до OUT',
  );
  // ⛔ Дата чинності — раніше за період: версію добирають за датою ПЕРІОДУ.
  await ok(
    await editor.post(`${vBase}/publish`, {
      data: { changeReason: 'e2e: AN-180 рядок без входів', effectiveFrom: `${String(Math.floor(periodKey / 100) - 1)}-01-01` },
    }),
    'публікація методології',
  );

  return { documentId: document.documentId, periodKey, sheetDefId: structure.sheets[0]?.id ?? 0, methodologyCode, emptyRowKey: empty?.rowKey ?? '' };
}

/** Ставить перерахунок документа в чергу і чекає кінця задачі (Succeeded). */
export async function recalculate(page: Page, arranged: Arranged): Promise<void> {
  const accepted = await ok<{ jobId: string }>(
    await page.request.post(`/api/v1/documents/${String(arranged.documentId)}/recalculate`, { data: { periodKey: arranged.periodKey } }),
    'перерахунок',
  );
  await expect
    .poll(
      async () => {
        const response = await page.request.get(`/api/v1/jobs/${encodeURIComponent(accepted.jobId)}`);
        if (!response.ok()) return `HTTP ${String(response.status())}`;

        return ((await response.json()) as { state?: string }).state ?? 'unknown';
      },
      { timeout: 120_000, intervals: [500, 1_000, 2_000], message: 'задача перерахунку не дійшла до Succeeded' },
    )
    .toBe('Succeeded');
}

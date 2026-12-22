import { expect, test, type APIRequestContext, type APIResponse, type Page, type Request } from '@playwright/test';
import { overSeen, type SeenRow } from './seenCell';

/**
 * ✎ ux-b48-commit-requests (AC-1, стеля людини 15.12: <= 4 запити на коміт комірки): коміт комірки в документі «рік» (>= 2 аркуші,
 * розкладка `YearWithMonthColumns`, відкрита панель Issues) — запити коміту, і лічильники Issues/вкладок одразу після `settle`
 * (без другого читання переліку проблем). Документ створюється фікстурою; жодних ідентифікаторів стенда.
 * Запуск: workflow `e2e-stand` з `grep: yearCommitRequests`. ⛔ Без стенда файл ПАДАЄ, а не пропускається.
 *
 * ⚠ Фікстура без методологій: бейдж дерева «рядки без правила» (`table-no-rule-badge`) тут 0 — звіряється з тим, що панель не
 * називає таких рядків; число бейджа з прогонами методологій доводить vitest `commitRequestsAnyDocument` (відповідь settle).
 */
test.describe.configure({ mode: 'serial', timeout: 600_000 });

const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const MonthHeader = (m: number): string => `Month ${String(m).padStart(2, '0')}`;

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

function column(ordinal: number, header: string, dataType: 'String' | 'Decimal', month: number | null, required = false): Record<string, unknown> {
  return {
    headerL10n: { en: header },
    ordinal,
    dataType,
    isRequired: required,
    isReadOnly: false,
    isHidden: false,
    precision: dataType === 'Decimal' ? 18 : null,
    scale: dataType === 'Decimal' ? 2 : null,
    defaultValue: null,
    displayFormat: null,
    lookupFilter: null,
    lookupRegistryDefId: null,
    styleId: null,
    unitId: null,
    ...(month === null ? {} : { isMonthColumn: true, monthNumber: month }),
  };
}

interface Arranged {
  readonly documentId: number;
  readonly projectId: number;
  readonly year: number;
  readonly anchor: number;
  readonly september: number;
  readonly october: number;
  readonly sheets: { readonly S1: number; readonly S2: number };
  readonly tables: { readonly T1: number; readonly T2: number };
}

interface TableRow {
  tableInstanceId: number;
  tableDefId: number;
  sheetCode: string;
  tableCode: string;
  sheetDefId: number;
}

async function arrange(request: APIRequestContext): Promise<Arranged> {
  const stamp = String(Date.now());
  const year = new Date().getUTCFullYear() - 1;

  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2EYear${stamp}`, nameL10n: { en: `E2E year ${stamp}` } } }),
    'шаблон',
  );
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }),
    'версія',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'розкладка «рік»');

  for (const [sheet, tableCode, name] of [['S1', 'T1', 'Year sheet'], ['S2', 'T2', 'Secret sheet']] as const) {
    await ok(
      await request.put(`${base}/sheets/${sheet}`, { data: { nameL10n: { en: name }, ordinal: sheet === 'S1' ? 1 : 2, isMandatory: true, isVisible: true, sheetGroup: null } }),
      `аркуш ${sheet}`,
    );
    const table = await ok<{ id: number }>(
      await request.put(`${base}/sheets/${sheet}/tables/${tableCode}`, {
        data: { nameL10n: { en: `${name} table` }, ordinal: 0, layoutKind: 'MonthsInColumns', rowMode: 'Dynamic', maxDynamicRows: 20 },
      }),
      `таблиця ${tableCode}`,
    );
    const columns: [string, Record<string, unknown>][] = [
      ['NAME', column(0, `${tableCode} name`, 'String', null)],
      ...Array.from({ length: 12 }, (_, i): [string, Record<string, unknown>] => [
        `M${String(i + 1).padStart(2, '0')}`,
        column(i + 1, MonthHeader(i + 1), 'Decimal', i + 1),
      ]),
    ];
    for (const [code, body] of columns) {
      await ok(await request.put(`${base}/tables/${String(table.id)}/columns/${code}`, { data: body }), `стовпець ${tableCode}.${code}`);
    }
    // Правило рядка «жовтень ≤ 5»: правка 10 у жовтні дає зауваження — його знаходить прогін жовтня.
    await ok(
      await request.put(`${base}/tables/${String(table.id)}/validation-rules/OCT_CAP`, {
        data: { columnDefId: null, expression: '[M10] <= 5', isActive: true, messageL10n: { en: `October of ${tableCode} is above 5` }, scope: 1, severity: 'Warning' },
      }),
      `правило ${tableCode}`,
    );
  }
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: документ «рік» (LAND-YEAR L7)' } }), 'публікація');

  // Політика з довгою пільгою: усі місяці минулого року відкриті — правка вересня й жовтня проходить.
  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', {
      data: { code: `E2EYr${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 },
    }),
    'політика періодів',
  );
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy', // AC-35: a new project starts in owner mode; this world relies on role grants
        code: `E2EYrPrj${stamp}`, nameL10n: { en: `E2E year project ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
        templateVersionId: version.versionId, periodPolicyId: policy.id, year,
      },
    }),
    'проєкт',
  );
  // ✎ project-window (рішення 13.12): новий проєкт успадковує системне вікно (45 днів) — «year grace» політики на нього не
  // діє; широке вікно для минулого року задає дія «вікно проєкту».
  await ok(
    await request.put(`/api/v1/projects/${String(project.projectId)}/window`, { data: { offsetDays: 3600, reason: 'e2e: wide project window' } }),
    'вікно проєкту',
  );
  await ok(await request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'активація');

  const structure = await ok<{ layout: string; sheets: { id: number; code: string }[] }>(await request.get(`${base}/structure`), 'структура');
  expect(structure.layout).toBe('YearWithMonthColumns');
  const sheetId = (code: string): number => structure.sheets.find((s) => s.code === code)?.id ?? 0;
  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', {
      data: { projectId: project.projectId, sheetDefIds: structure.sheets.map((s) => s.id), templateVersionId: version.versionId },
    }),
    'документ',
  );
  const documentId = document.documentId;

  const anchor = year * 100 + 1;
  const september = year * 100 + 9;
  const october = year * 100 + 10;
  // Екземпляри всіх місяців (власники місячних колонок мають існувати).
  let anchorTables: TableRow[] = [];
  for (let m = 1; m <= 12; m += 1) {
    const rows = await ok<TableRow[]>(await request.get(`/api/v1/documents/${String(documentId)}/tables?periodKey=${String(year * 100 + m)}`), `таблиці ${String(m)}`);
    if (m === 1) anchorTables = rows;
  }
  const t1 = anchorTables.find((t) => t.tableCode === 'T1');
  const t2 = anchorTables.find((t) => t.tableCode === 'T2');
  if (t1 === undefined || t2 === undefined) throw new Error('у якоря немає таблиць T1/T2');

  // Рядок і правки вересня/жовтня через ЯКІР року — сервер веде місячні колонки до власників.
  for (const table of [t1, t2]) {
    await ok(await request.post(`/api/v1/documents/${String(documentId)}/rows`, { data: { tableInstanceId: table.tableInstanceId, rowKey: 'R1' } }), `рядок ${table.tableCode}`);
    for (const [code, value] of [['M09', 9], ['M10', 10]] as const) {
      const slice = await ok<{ rows: SeenRow[] }>(
        await request.get(`/api/v1/documents/${String(documentId)}/tables/${String(table.tableInstanceId)}`),
        `зріз ${table.tableCode}`,
      );
      const row = slice.rows.find((r) => r.rowKey === 'R1');
      if (row === undefined) throw new Error(`немає R1 у ${table.tableCode}`);
      await ok(
        await request.patch(`/api/v1/documents/${String(documentId)}/cells`, {
          data: {
            tableInstanceId: table.tableInstanceId, periodKey: anchor, origin: 'UserEdit',
            rows: [{ rowKey: 'R1', baseVersion: row.rowVersion, cells: [overSeen(row, { columnCode: code, value })] }],
          },
        }),
        `правка ${table.tableCode}.${code}`,
      );
    }
  }

  // Перевірка — лише за ЖОВТЕНЬ: якір року не перевіряли (правило OCT_CAP → зауваження обох таблиць).
  const validated = await ok<{ messages: { tableDefId: number }[] }>(
    await request.post(`/api/v1/documents/${String(documentId)}/validate`, { data: { periodKey: october } }),
    'перевірка жовтня',
  );
  expect(validated.messages.some((m) => m.tableDefId === t1.tableDefId), 'прогін жовтня без зауваження T1').toBe(true);
  expect(validated.messages.some((m) => m.tableDefId === t2.tableDefId), 'прогін жовтня без зауваження T2').toBe(true);

  return {
    documentId, projectId: project.projectId, year, anchor, september, october,
    sheets: { S1: sheetId('S1'), S2: sheetId('S2') }, tables: { T1: t1.tableDefId, T2: t2.tableDefId },
  };
}



const cellAt = (page: Page, col: number, row: number) =>
  page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="${String(col)}"][data-rgrow="${String(row)}"]`).first();

test('yearCommitRequests: committing one cell of a year document sends <= 4 API requests and Issues counters agree at once', async ({ browser }) => {
  const context = await browser.newContext();
  const login = await context.request.post('/api/v1/login/local', { data: { userName: Admin.userName, password: Admin.password } });
  expect(login.ok(), `login: ${String(login.status())}`).toBe(true);
  const arranged = await arrange(context.request);
  const page = await context.newPage();
  await page.setViewportSize({ width: 1366, height: 900 });
  await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.anchor)}&panel=issues`);
  const aside = page.locator('aside.ecr-insp');
  await expect(aside).toBeVisible({ timeout: 90_000 });
  await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
  await page.waitForTimeout(8_000);

  const seen: string[] = [];
  const onRequest = (request: Request): void => {
    const url = new URL(request.url());
    if (url.pathname.startsWith('/api/')) seen.push(`${request.method()} ${url.pathname.replace(/\d{3,}/g, 'N')}${url.search.includes('issues=true') ? ' issues' : ''}`);
  };
  const commit = async (value: string): Promise<string[]> => {
    await cellAt(page, 1, 0).click();
    await page.waitForTimeout(300);
    seen.length = 0;
    page.on('request', onRequest);
    await page.keyboard.type(value);
    await page.keyboard.press('Enter');
    await expect(cellAt(page, 1, 0)).toHaveText(`${value}.00`, { timeout: 10_000 });
    await page.waitForTimeout(6_000);
    page.off('request', onRequest);
    return [...seen];
  };
  const first = await commit('3');
  const second = await commit('4');
  const NL = String.fromCharCode(10);
  console.log(`MEASURE year-commit-requests first=${String(first.length)} second=${String(second.length)}${NL}--first${NL}${first.join(NL)}${NL}--second${NL}${second.join(NL)}`);
  // `source-impact` (разова на сесію) і опитування «моїх задач» у стелю не входять — як в `uxB48Meds`.
  const perCommit = (list: string[]): string[] => list.filter((line) => !/source-impact|GET \/api\/v1\/jobs$/.test(line));
  expect(perCommit(second).length, `другий коміт:${NL}${perCommit(second).join(NL)}`).toBeLessThanOrEqual(4);
  expect(perCommit(first).length, `перший коміт:${NL}${perCommit(first).join(NL)}`).toBeLessThanOrEqual(5);
  expect(second.filter((line) => /calculation-issues/.test(line)), 'окреме читання переліку проблем після коміту').toEqual([]);

  // Лічильники: жовтень > 5 дає зауваження правила OCT_CAP — рядок у Issues є, бейджів «без правила» в дереві немає.
  const whole = aside.getByTestId('issues-scope').getByText(/^Whole document/);
  if (await whole.isVisible().catch(() => false)) await whole.click();
  const items = await aside.locator('[data-issue-id]').count();
  expect(items, 'Issues показує зауваження жовтня').toBeGreaterThan(0);
  await expect(page.getByTestId('table-no-rule-badge')).toHaveCount(0);
  await context.close();
});

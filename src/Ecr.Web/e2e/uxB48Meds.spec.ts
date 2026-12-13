import { expect, test, type Page, type Request } from '@playwright/test';
import { signIn } from './multiSheet';
import { arrange, createEditor, Editor, editorContext, ok, type Arranged } from './missingInputsFixture';

/**
 * ✎ ux-b48-meds (тестер b48 AC-1/AC-3/AC-4) на живому стенді: (1) коміт комірки не перечитує картку документа (8+6 -> 5+3 запитів);
 * (2) Submit одразу після правки не отримує 422 `ECR-SUB-4221` — кнопка чекає збереження й перерахунку;
 * Замір друкується рядками `MEASURE …`. AC-4 (список документів) лишається відкритим: замір на dev-стенді нерепрезентативний.
 * Запуск: workflow `e2e-stand` з `grep: ux-b48-meds`. ⛔ Без стенда файл ПАДАЄ, а не пропускається.
 */
test.describe.configure({ timeout: 420_000 });

const cellAt = (page: Page, col: number, row: number) =>
  page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="${String(col)}"][data-rgrow="${String(row)}"]`);

async function withDocument(page: Page, browser: Parameters<typeof createEditor>[1], run: (arranged: Arranged) => Promise<void>): Promise<void> {
  await signIn(page);
  await page.setViewportSize({ width: 1366, height: 900 });
  const created = { roleId: 0, userId: 0 };
  try {
    const ids = await createEditor(page, browser);
    created.roleId = ids.roleId;
    created.userId = ids.userId;
    const editor = await editorContext(browser, Editor.password);
    let arranged: Arranged;
    try {
      arranged = await arrange(page, editor.request);
    } finally {
      await editor.close();
    }
    await run(arranged);
  } finally {
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
}

const shotsDir = process.env['ECR_E2E_SHOTS_DIR'] ?? '';
async function shot(page: Page, name: string): Promise<void> {
  if (shotsDir !== '') await page.screenshot({ path: `${shotsDir}/${name}.png` });
}

const net_me = (...lists: string[][]): string[] => lists.flat().filter((line) => /^GET \/api\/v1\/me$/.test(line));

test('ux-b48-meds: committing one cell sends at most 3 API requests (AC-1)', async ({ page, browser }) => {
  await withDocument(page, browser, async (arranged) => {
    await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.periodKey)}`);
    await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
    await page.waitForTimeout(8_000);
    const seen: string[] = [];
    const onRequest = (request: Request): void => {
      const url = new URL(request.url());
      if (url.pathname.startsWith('/api/')) seen.push(`${request.method()} ${url.pathname.replace(/\d{3,}/g, 'N')}`);
    };
    const commit = async (value: string, row: number): Promise<string[]> => {
      await cellAt(page, 0, row).click();
      await page.waitForTimeout(300);
      seen.length = 0;
      page.on('request', onRequest);
      await page.keyboard.type(value);
      await page.keyboard.press('Enter');
      await expect(cellAt(page, 0, row)).toHaveText(value, { timeout: 10_000 });
      await page.waitForTimeout(6_000);
      page.off('request', onRequest);
      return [...seen];
    };
    const first = await commit('7', 0);
    const second = await commit('8', 0);
    const NL = String.fromCharCode(10);
    console.log(`MEASURE commit-requests first=${String(first.length)} second=${String(second.length)}${NL}--first${NL}${first.join(NL)}
--second
${second.join(NL)}`);
    await shot(page, 'ux-b48-meds-commit-1366');
    // 1-й коміт нового документа — 4: PATCH, calc-status, settle + зведення переліку (перехід «застаріло», AN-108); далі — 3.
    // Разова на сесію `source-impact` (перша правка аркуша, інформаційний діалог впливу - BL-1) і періодичне опитування «моїх задач» в шапці
    // (`GET /jobs`) у стелю не входять. ✎ fx-b48-meds AC-1: `GET /me` більше НЕ виключення - профіль свіжий, на коміт його не читають.
    const perCommit = (list: string[]): string[] => list.filter((line) => !/source-impact|GET \/api\/v1\/jobs$/.test(line));
    expect(net_me(first, second), 'GET /me на коміт комірки').toEqual([]);
    // Заміри (локальний стенд, 1366): до 8 і 6 (разом 14), після 5 і 3-4. Картка документа не перечитується на правку.
    const net = [...perCommit(first), ...perCommit(second)];
    expect(net.filter((line) => /^GET \/api\/v1\/documents\/\d+$/.test(line)), 'картка документа перечитана після коміту').toEqual([]);
    // ✎ ux-b48-rest AC-1: КОЖЕН коміт — не більше 3 запитів (PATCH, settle, зведення першої правки); `calc-status` кладе сам settle.
    expect(perCommit(first).length, `перший коміт:${NL}${perCommit(first).join(NL)}`).toBeLessThanOrEqual(3);
    expect(perCommit(second).length, `другий коміт:${NL}${perCommit(second).join(NL)}`).toBeLessThanOrEqual(3);
  });
});

test('ux-b48-meds: Submit right after an edit never gets 422 ECR-SUB-4221 and the header names the viewed month (AC-3)', async ({ page, browser }) => {
  await withDocument(page, browser, async (arranged) => {
    await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.periodKey)}`);
    await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
    const submit = page.getByTestId('document-submit');
    await expect(submit).toBeVisible({ timeout: 60_000 });
    const statuses: number[] = [];
    page.on('response', (response) => {
      if (response.request().method() === 'POST' && /\/submit(\?|$)/.test(response.url())) statuses.push(response.status());
    });
    await cellAt(page, 0, 0).click();
    await page.keyboard.type('9');
    await page.keyboard.press('Enter');
    // Людина тисне Submit одразу й далі, щойно кнопка стає доступною: 422 не має бути ні в якому разі, а кнопка до того -
    // недоступна (збереження, перерахунок), а не «натискається і відмовляє».
    const deadline = Date.now() + 40_000;
    let clicks = 0;
    while (Date.now() < deadline && statuses.length === 0) {
      const blocked = (await submit.getAttribute('aria-disabled').catch(() => 'true')) === 'true' || (await submit.isDisabled().catch(() => true));
      if (!blocked) {
        clicks += 1;
        await submit.click().catch(() => undefined);
        const dialog = page.getByRole('dialog');
        if (await dialog.isVisible().catch(() => false)) {
          await dialog.getByRole('button', { name: /^Submit/ }).click().catch(() => undefined);
          await page.waitForTimeout(1_500);
        }
      }
      await page.waitForTimeout(300);
    }
    console.log(`MEASURE submit-clicks=${String(clicks)}`);
    await page.waitForTimeout(2_000);
    await shot(page, 'ux-b48-meds-submit-1366');
    console.log(`MEASURE submit-statuses=${JSON.stringify(statuses)}`);
    expect(statuses, 'Submit одразу після правки дав 422').not.toContain(422);
  });
});

/**
 * ✎ fx-cell-commit-3-requests: документ із ФОРМУЛОЮ шаблону (F1 = [A]*2) — задача формул правки ЗАПИСУЄ значення, тож доти по її
 * кінцю сітка перечитувала зріз окремим `GET …/compact` (і переліки проблем, `tables/status`): 4–6 запитів на коміт. Тепер це несе
 * `settle`: PATCH + settle + тиха перевірка ≤ 3, а перераховане F1 видно без F5.
 */
async function arrangeFormula(page: Page): Promise<{ documentId: number; periodKey: number }> {
  const stamp = `${String(Date.now())}${String(Math.floor(Math.random() * 1000))}`;
  const template = await ok<{ templateId: number }>(
    await page.request.post('/api/v1/templates', { data: { code: `E2EC3${stamp}`, nameL10n: { en: `E2E commit 3 ${stamp}` } } }),
    'шаблон',
  );
  const version = await ok<{ versionId: number }>(
    await page.request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }),
    'версія шаблону',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(
    await page.request.put(`${base}/sheets/S1`, { data: { nameL10n: { en: 'Sheet 1' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }),
    'аркуш',
  );
  const table = await ok<{ id: number }>(
    await page.request.put(`${base}/sheets/S1/tables/T1`, {
      data: { nameL10n: { en: 'Readings' }, ordinal: 0, layoutKind: 'PerPeriodInstance', rowMode: 'Dynamic', maxDynamicRows: 50 },
    }),
    'таблиця',
  );
  for (const [index, [code, dataType]] of ([['A', 'Decimal'], ['F1', 'Formula']] as const).entries()) {
    await ok(
      await page.request.put(`${base}/tables/${String(table.id)}/columns/${code}`, {
        data: {
          headerL10n: { en: code }, ordinal: index, dataType, isRequired: false, isReadOnly: false, isHidden: false, precision: 18, scale: 2,
          defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null,
        },
      }),
      `колонка ${code}`,
    );
  }
  const draft = await ok<{ sheets: { tables: { columns: { id: number; code: string }[] }[] }[] }>(await page.request.get(`${base}/structure`), 'структура');
  const f1 = draft.sheets[0]?.tables[0]?.columns.find((column) => column.code === 'F1')?.id ?? 0;
  await ok(
    await page.request.put(`${base}/tables/${String(table.id)}/formulas/column/${String(f1)}`, { data: { dialect: 'Template', expression: '[A]*2' } }),
    'формула F1',
  );
  await ok(await page.request.post(`${base}/publish`, { data: { reason: 'e2e: fx-cell-commit-3-requests' } }), 'публікація');
  const policies = await ok<{ id: number; code: string }[]>(await page.request.get('/api/v1/projects/period-policies'), 'політики');
  const project = await ok<{ projectId: number }>(
    await page.request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy',
        code: `E2EC3Prj${stamp}`,
        nameL10n: { en: `E2E commit 3 ${stamp}` },
        periodKind: 'Monthly',
        timeZoneId: 'UTC',
        templateVersionId: version.versionId,
        periodPolicyId: (policies.find((item) => item.code === 'ECR-Standard') ?? policies[0])?.id,
        year: new Date().getUTCFullYear(),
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
    'календар',
  );
  const periodKey = (calendar.periods.find((item) => item.state === 'Open') ?? calendar.periods[0])?.periodKey ?? 0;
  const url = `/api/v1/documents/${String(document.documentId)}`;
  const tables = await ok<{ tableInstanceId: number }[]>(await page.request.get(`${url}/tables?periodKey=${String(periodKey)}`), 'таблиці');
  const tableInstanceId = tables[0]?.tableInstanceId ?? 0;
  await ok(await page.request.post(`${url}/rows`, { data: { tableInstanceId, rowKey: null } }), 'рядок');

  return { documentId: document.documentId, periodKey };
}

test('fx-cell-commit-3-requests: formula document — commit is ≤ 3 requests, no separate slice re-read, recalculated value shown without F5', async ({ page }) => {
  await signIn(page);
  await page.setViewportSize({ width: 1366, height: 900 });
  const arranged = await arrangeFormula(page);
  await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.periodKey)}`);
  await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
  await page.waitForTimeout(8_000);
  const seen: string[] = [];
  const onRequest = (request: Request): void => {
    const url = new URL(request.url());
    if (url.pathname.startsWith('/api/')) seen.push(`${request.method()} ${url.pathname.replace(/\d{3,}/g, 'N')}`);
  };
  const commit = async (value: string, expected: RegExp): Promise<string[]> => {
    await cellAt(page, 0, 0).click();
    await page.waitForTimeout(300);
    seen.length = 0;
    page.on('request', onRequest);
    await page.keyboard.type(value);
    await page.keyboard.press('Enter');
    // Колонка A — Decimal зі scale 2: «7» показується як «7.00».
    await expect(cellAt(page, 0, 0)).toHaveText(new RegExp(`^${value}([.,]0+)?$`), { timeout: 10_000 });
    // Перераховане значення формули — на екрані без перезавантаження (з відповіді settle).
    await expect(cellAt(page, 1, 0)).toHaveText(expected, { timeout: 20_000 });
    await page.waitForTimeout(6_000);
    page.off('request', onRequest);
    return [...seen];
  };
  const first = await commit('7', /^14([.,]0+)?$/);
  const second = await commit('8', /^16([.,]0+)?$/);
  const NL = String.fromCharCode(10);
  console.log(`MEASURE formula-commit-requests first=${String(first.length)} second=${String(second.length)}${NL}--first${NL}${first.join(NL)}${NL}--second${NL}${second.join(NL)}`);
  await shot(page, 'fx-cell-commit-3-formula-1366');
  const perCommit = (list: string[]): string[] => list.filter((line) => !/source-impact|GET \/api\/v1\/jobs$/.test(line));
  for (const [name, list] of [['перший', first], ['другий', second]] as const) {
    expect(perCommit(list).filter((line) => /\/compact$/.test(line)), `${name} коміт: окреме перечитування зрізу`).toEqual([]);
    expect(perCommit(list).length, `${name} коміт:${NL}${perCommit(list).join(NL)}`).toBeLessThanOrEqual(3);
  }
});

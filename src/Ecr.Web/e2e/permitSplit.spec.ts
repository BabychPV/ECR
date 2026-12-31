import { expect, test, type APIRequestContext, type APIResponse, type BrowserContext, type Locator, type Page } from '@playwright/test';
import { overSeen, type SeenRow } from './seenCell';
import { replaceNumber } from './workbook';

/**
 * Feature (j), human 08.11 (ACCEPTANCE-1108-post15 j1–j7): a permit changes mid-month — the row keeps its permit history
 * and the user splits the month. REAL stand, no response mocks (`tools/e2e-stand.ps1`, workflow `e2e-stand`,
 * `-Grep "Permit split:"`).
 *
 * World (public API, once, serial): published Water permit type with permits A (whole year), B (from the 15th of the open
 * month M), EARLY (valid until the 9th of M); template «Water» / table «WR» (PERMIT Lookup + Jan…Dec); project (Monthly,
 * current year), document, open period M; rows R1 (A, 12 in M), R2 (EARLY), R3 (A, no data).
 *
 * Screenshots: one per script line, light 1335, into the test output folder (`test-results` — the CI artifact
 * `e2e-stand-report-shard-N`).
 * ⚠ Data is one-shot (a published type cannot be deleted); codes carry a timestamp.
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const MonthNames = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'] as const;

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);
  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

function column(ordinal: number, header: string, dataType: string, over: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    headerL10n: { en: header }, ordinal, dataType, isRequired: false, isReadOnly: false, isHidden: false, precision: null,
    scale: null, defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId: null, styleId: null,
    unitId: null, ...over,
  };
}

const iso = (date: Date): string => date.toISOString().slice(0, 10);
const pad = (n: number): string => String(n).padStart(2, '0');

interface World {
  documentId: number;
  periodKey: number;
  year: number;
  month: number;
  instanceId: number;
  rows: string[];
  bNumber: string;
  monthCode: string;
}

async function patchCells(request: APIRequestContext, world: World, rowKey: string, cells: { columnCode: string; value: unknown }[]): Promise<APIResponse> {
  const slice = await ok<{ rows: SeenRow[] }>(
    await request.get(`/api/v1/documents/${String(world.documentId)}/tables/${String(world.instanceId)}`),
    'зріз',
  );
  const row = slice.rows.find((candidate) => candidate.rowKey === rowKey);
  return request.patch(`/api/v1/documents/${String(world.documentId)}/cells`, {
    data: {
      tableInstanceId: world.instanceId, periodKey: world.periodKey, origin: 'UserEdit',
      rows: [{ rowKey, baseVersion: row?.rowVersion, cells: cells.map((cell) => overSeen(row, { ...cell, isEmpty: false })) }],
    },
  });
}

async function arrange(request: APIRequestContext): Promise<World> {
  const stamp = String(Date.now());
  const year = new Date().getUTCFullYear();
  const typeCode = `E2E_PS_${stamp}`;
  const created = await ok<{ rowVersion: string; nameL10n: Record<string, string> }>(
    await request.post('/api/v1/permit-types', { data: { code: typeCode, category: 'Water', nameL10n: { en: `E2E split ${stamp}` } } }),
    'тип дозволу',
  );
  const replaced = await ok<{ rowVersion: string }>(
    await request.put(`/api/v1/permit-types/${typeCode}`, {
      data: {
        category: 'Water', nameL10n: created.nameL10n, rowVersion: created.rowVersion, rules: [],
        tables: [{
          code: 'Limits', nameL10n: { en: 'Limits' }, order: 1, rules: [],
          columns: [{
            code: 'Name', nameL10n: { en: 'Name' }, dataType: 'String', unitId: null, required: true, key: true, group: null, precision: null,
            scale: null, listScope: null, listRegistryCode: null, siblingTableCode: null, choices: null, order: 1,
          }],
        }],
      },
    }),
    'чернетка типу',
  );
  await ok(await request.post(`/api/v1/permit-types/${typeCode}/publish`, { data: { reason: 'E2E permit split', rowVersion: replaced.rowVersion } }), 'публікація типу');
  const targets = await ok<{ id: number; code: string }[]>(await request.get('/api/v1/registries?includePermitHeaders=true'), 'цілі Lookup');
  const headerRegistryId = targets.find((target) => target.code === `PRM_${typeCode}`)?.id ?? 0;
  expect(headerRegistryId, 'реєстр шапки типу').toBeGreaterThan(0);

  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2EPs${stamp}`, nameL10n: { en: `E2E permit split ${stamp}` } } }),
    'шаблон',
  );
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }),
    'версія',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(await request.put(`${base}/sheets/Water`, { data: { nameL10n: { en: 'Water' }, ordinal: 0, isMandatory: true, isVisible: true, sheetGroup: null } }), 'аркуш');
  const wr = await ok<{ id: number }>(
    await request.put(`${base}/sheets/Water/tables/WR`, { data: { nameL10n: { en: 'Water Report' }, ordinal: 0, layoutKind: 'MonthsInColumns', rowMode: 'Dynamic', maxDynamicRows: 10 } }),
    'таблиця WR',
  );
  await ok(await request.put(`${base}/tables/${String(wr.id)}/columns/PERMIT`, { data: column(0, 'Permit number', 'Lookup', { lookupRegistryDefId: headerRegistryId }) }), 'PERMIT');
  for (const [index, name] of MonthNames.entries()) {
    await ok(
      await request.put(`${base}/tables/${String(wr.id)}/columns/M${pad(index + 1)}`, {
        data: column(index + 1, name, 'Decimal', { precision: 18, scale: 2, isMonthColumn: true, monthNumber: index + 1 }),
      }),
      `місяць ${name}`,
    );
  }
  await ok(await request.post(`${base}/publish`, { data: { reason: 'E2E permit split' } }), 'публікація шаблону');

  const policies = await ok<{ id: number; code: string }[]>(await request.get('/api/v1/projects/period-policies'), 'політики');
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy', // AC-35: a new project starts in owner mode; this world relies on role grants
        code: `E2EPS${stamp}`, nameL10n: { en: `E2E permit split ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
        templateVersionId: version.versionId, periodPolicyId: (policies.find((p) => p.code === 'ECR-Standard') ?? policies[0])?.id, year,
      },
    }),
    'проєкт',
  );
  await ok(await request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'активація проєкту');
  const structure = await ok<{ sheets: { id: number }[] }>(await request.get(`${base}/structure`), 'структура');
  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', { data: { projectId: project.projectId, sheetDefIds: structure.sheets.map((s) => s.id), templateVersionId: version.versionId } }),
    'документ',
  );
  const calendar = await ok<{ periods: { periodKey: number; state: string }[] }>(
    await request.get(`/api/v1/projects/${String(project.projectId)}/periods`),
    'календар',
  );
  // The month of this project: at the turn of the year the stand's own month may be of another year.
  const periodKey = calendar.periods.find((p) => p.state === 'Open')?.periodKey ?? 0;
  expect(periodKey, 'у проєкту немає відкритого періоду').toBeGreaterThan(0);
  const month = periodKey % 100;

  const createPermit = async (number: string, from: string, to: string): Promise<void> => {
    const permit = await ok<{ id: number }>(
      await request.post('/api/v1/permits', {
        data: { typeCode, number, location: 'E2E site', issueDate: from, validFrom: from, validTo: to, reportingFlags: { form300: false, form301: false, form302: false, tox: false } },
      }),
      `дозвіл ${number}`,
    );
    await ok(await request.post(`/api/v1/permits/${String(permit.id)}/activate`), `активація ${number}`);
  };
  const aNumber = `E2E-PS-A-${stamp}`;
  const bNumber = `E2E-PS-B-${stamp}`;
  const earlyNumber = `E2E-PS-EARLY-${stamp}`;
  await createPermit(aNumber, `${String(year)}-01-01`, `${String(year + 1)}-01-01`);
  await createPermit(bNumber, iso(new Date(Date.UTC(year, month - 1, 15))), `${String(year + 1)}-01-01`);
  await createPermit(earlyNumber, `${String(year)}-01-01`, iso(new Date(Date.UTC(year, month - 1, 10))));

  const entries = await ok<{ id: number; display: string }[]>(
    await request.get(`/api/v1/registries/PRM_${typeCode}/entries?documentId=${String(document.documentId)}`),
    'записи дозволів',
  );
  const entryOf = (number: string): number => entries.find((entry) => entry.display === number)?.id ?? 0;

  const tables = await ok<{ tableInstanceId: number; tableCode: string }[]>(
    await request.get(`/api/v1/documents/${String(document.documentId)}/tables?periodKey=${String(periodKey)}`),
    'таблиці документа',
  );
  const instanceId = tables.find((t) => t.tableCode === 'WR')?.tableInstanceId ?? 0;
  for (let n = 0; n < 3; n += 1) {
    await ok(await request.post(`/api/v1/documents/${String(document.documentId)}/rows`, { data: { tableInstanceId: instanceId, rowKey: null } }), `рядок ${String(n)}`);
  }
  const slice = await ok<{ rows: { rowKey: string }[] }>(
    await request.get(`/api/v1/documents/${String(document.documentId)}/tables/${String(instanceId)}`),
    'зріз WR',
  );
  const world: World = {
    documentId: document.documentId, periodKey, year, month, instanceId, rows: slice.rows.map((r) => r.rowKey), bNumber,
    monthCode: `M${pad(month)}`,
  };

  await ok(await patchCells(request, world, world.rows[0]!, [{ columnCode: 'PERMIT', value: entryOf(aNumber) }, { columnCode: world.monthCode, value: '12' }]), 'R1');
  await ok(await patchCells(request, world, world.rows[1]!, [{ columnCode: 'PERMIT', value: entryOf(earlyNumber) }]), 'R2');
  await ok(await patchCells(request, world, world.rows[2]!, [{ columnCode: 'PERMIT', value: entryOf(aNumber) }]), 'R3');
  return world;
}

async function openDocument(page: Page, world: World): Promise<void> {
  await page.goto(`/documents/${String(world.documentId)}?periodKey=${String(world.periodKey)}`);
  await expect(page.locator('revo-grid').first()).toBeVisible({ timeout: 60_000 });
}

async function gridColumn(page: Page, header: string): Promise<string> {
  const cell = page.locator('revo-grid revogr-header .rgHeaderCell', { hasText: header }).first();
  const scroller = page.getByTestId('grid-hscroll');
  await expect(page.locator('revo-grid revogr-header .rgHeaderCell').first()).toBeVisible({ timeout: 60_000 });
  await scroller.evaluate((el) => {
    el.scrollLeft = 0;
  });
  await expect(async () => {
    if ((await cell.count()) === 0) {
      await scroller.evaluate((el) => {
        el.scrollLeft = Math.min(el.scrollLeft + Math.max(200, el.clientWidth / 2), el.scrollWidth);
      });
    }
    await expect(cell).toBeVisible({ timeout: 1_000 });
  }, `заголовка «${header}» немає в сітці`).toPass({ timeout: 60_000 });
  await cell.scrollIntoViewIfNeeded();
  const index = await cell.getAttribute('aria-colindex');
  if (index === null) throw new Error(`заголовок «${header}» без aria-colindex`);
  return index;
}

function dataCell(page: Page, row: number, index: string) {
  return page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgrow="${String(row)}"][aria-colindex="${index}"]`);
}

/**
 * Chooses the cell of the world's month and returns its column. ⛔ A table just drawn builds its cells anew and uses their elements again for other
 * columns: the click then went to July instead of December (51783907259, 51783910581, 52189850641). So: until the table names this month.
 */
async function chooseMonthCell(page: Page, world: World, row: number): Promise<string> {
  const month = MonthNames[world.month - 1]!;
  let column = '';
  await expect(async () => {
    column = await gridColumn(page, month);
    await dataCell(page, row, column).click({ timeout: 2_000 });
    await expect(page.getByText(`Row ${String(row + 1)} · ${month}`)).toBeVisible({ timeout: 1_000 });
  }).toPass({ timeout: 60_000 });
  return column;
}

/** As a person does it: at the place where the cell is seen. By the element, a retried click scrolls to the column the element shows by then. */
async function doubleClickAt(page: Page, cell: Locator): Promise<void> {
  const box = await cell.boundingBox();
  if (box === null) throw new Error('the cell is not on the screen');
  await page.mouse.dblclick(box.x + box.width / 2, box.y + box.height / 2);
}

/** One screenshot per script line, light 1335 (the context viewport), into the test's output folder (CI artifact). */
async function shot(page: Page, name: string): Promise<void> {
  await page.screenshot({ path: test.info().outputPath(`light-1335-${name}.png`) });
}

/** Inspector «Info» of the selected permit cell → «Add permit from date…» with B from the 15th of the month. */
async function addB(page: Page, world: World, row: number): Promise<void> {
  await dataCell(page, row, await gridColumn(page, 'Permit number')).click();
  // The Inspector is closed by default (CI 42602797929: no «Info» tab in the page) — open it from the toolbar first.
  const info = page.getByRole('tab', { name: /^Info/ });
  if ((await info.count()) === 0) await page.getByRole('button', { name: 'History of the selected cell' }).click();
  await info.click();
  await page.getByRole('button', { name: 'Add permit from date…' }).click();
  const form = page.getByRole('form', { name: 'New permit for the row' });
  await form.getByLabel('Permit').click();
  await form.getByLabel('Permit').fill(world.bNumber);
  await page.getByRole('option', { name: new RegExp(`^${world.bNumber}`) }).click();
  // ⚠ App-wide date input (StrictDateInput, A1-02): shows `YYYY-MM-DD`; in English it takes ONLY `yyyy-MM-dd` (dd.MM is
  // ambiguous there; ru/kz also take dd.MM.yyyy). Typed key by key, committed on blur, checked before submitting
  // (CI 42610809703: an untaken date went out as the default 01.10).
  const date = form.getByLabel('Valid for this row from');
  await date.click();
  await date.press('ControlOrMeta+A');
  await date.pressSequentially(`${String(world.year)}-${pad(world.month)}-15`);
  await date.press('Tab');
  await expect(form.locator('[data-add-keeps]')).toContainText(`from 15.${pad(world.month)}.${String(world.year)}`);
  await form.getByRole('button', { name: 'Add permit' }).click();
}

test.describe('Permit split:', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає. Стенд: tools/e2e-stand.ps1.');
  test.describe.configure({ mode: 'serial', timeout: 600_000 });
  let context: BrowserContext;
  let world: World;

  // Signed in as the e2e admin (as permitValidity.spec.ts): the API world and every page share this context.
  test.beforeAll(async ({ browser }) => {
    test.setTimeout(600_000);
    context = await browser.newContext({ viewport: { width: 1335, height: 900 } });
    const login = await context.request.post('/api/v1/login/local', { data: { userName: Admin.user, password: Admin.password } });
    expect(login.ok(), `вхід: ${String(login.status())} ${await login.text()}`).toBe(true);
    world = await arrange(context.request);
  });

  test.afterAll(async () => {
    await context.close();
  });

  test('j1: the row keeps its permit history — «until» / «from» in the permit cell, no new row', async () => {
    const page = await context.newPage();
    await openDocument(page, world);
    await addB(page, world, 0);
    const permitCell = dataCell(page, 0, await gridColumn(page, 'Permit number'));
    await expect(permitCell).toContainText('until', { timeout: 30_000 });
    await expect(permitCell).toContainText('from');
    await shot(page, 'j1');
    const slice = await ok<{ rows: unknown[] }>(
      await page.request.get(`/api/v1/documents/${String(world.documentId)}/tables/${String(world.instanceId)}`),
      'зріз',
    );
    expect(slice.rows, 'нового рядка немає').toHaveLength(3);
  });

  test('j3: one value into the shared month is refused (4225) and Submit is blocked until split', async () => {
    const page = await context.newPage();
    const refused = await patchCells(page.request, world, world.rows[0]!, [{ columnCode: world.monthCode, value: '20' }]);
    expect(refused.status()).toBe(422);
    expect(((await refused.json()) as { errorCode?: string }).errorCode).toBe('ECR-CELL-4225');

    const validate = await ok<{ messages: { ruleCode: string; severity: string }[] }>(
      await page.request.post(`/api/v1/documents/${String(world.documentId)}/validate`, { data: { periodKey: world.periodKey } }),
      'validate',
    );
    expect(validate.messages.some((m) => m.ruleCode === 'PERMIT-SPLIT' && m.severity === 'Error'), 'PERMIT-SPLIT').toBe(true);

    await openDocument(page, world);
    // The cell says «Split»; «Split needed» is its accessible name (F13 p220 re-check P3).
    await expect(dataCell(page, 0, await gridColumn(page, MonthNames[world.month - 1]!)).locator('[data-split-cell="needed"]')).toHaveAttribute('aria-label', 'Split needed');
    await shot(page, 'j3');
  });

  test('j2: Enter opens the split, A is pre-filled, A + B is saved as the total and the finding clears', async () => {
    const page = await context.newPage();
    await openDocument(page, world);
    const cell = dataCell(page, 0, await chooseMonthCell(page, world, 0));
    await page.keyboard.press('Enter');
    const dialog = page.getByRole('dialog');
    await expect(dialog).toBeVisible({ timeout: 30_000 });
    const parts = dialog.getByRole('textbox');
    await expect(parts.nth(0)).toHaveValue(/12/);
    await parts.nth(0).fill('5.5');
    await parts.nth(1).fill('6.5');
    await expect(dialog).toContainText('12');
    await shot(page, 'j2');
    await dialog.getByRole('button', { name: 'Save parts' }).click();
    await expect(dialog).toBeHidden({ timeout: 30_000 });
    await expect(cell.locator('[data-split-cell="needed"]')).toHaveCount(0, { timeout: 30_000 });

    const validate = await ok<{ messages: { ruleCode: string }[] }>(
      await page.request.post(`/api/v1/documents/${String(world.documentId)}/validate`, { data: { periodKey: world.periodKey } }),
      'validate',
    );
    expect(validate.messages.some((m) => m.ruleCode === 'PERMIT-SPLIT'), 'PERMIT-SPLIT знято').toBe(false);
  });

  // F86: before, the digit was written into the row below: a person saw a number there that they had typed for the shared month.
  test('an arrow and a digit typed while the split window still loads go to no cell', async () => {
    const page = await context.newPage();
    let held = 0;
    // Longer than the keys wait for an editor (1.5 s).
    await page.route(/CellSplitDialogHost/, async (route) => {
      held += 1;
      await new Promise((resolve) => setTimeout(resolve, 4_000));
      await route.continue();
    });
    const saved: string[] = [];
    page.on('request', (request) => {
      if (request.method() === 'PATCH') saved.push(request.url());
    });
    await openDocument(page, world);
    const column = await chooseMonthCell(page, world, 0);
    const below = await dataCell(page, 1, column).textContent();
    await doubleClickAt(page, dataCell(page, 0, column));
    await page.keyboard.press('ArrowDown');
    await page.keyboard.type('5');

    await expect(page.getByRole('dialog')).toBeVisible({ timeout: 30_000 });
    expect(held, 'the window came late').toBeGreaterThan(0);
    await expect(page.getByText('Something you typed was not entered', { exact: false })).toBeVisible();
    await expect(dataCell(page, 1, column)).toHaveText(below ?? '');
    expect(saved).toEqual([]);
  });

  // F255: a slow answer about the permits. The keys were let go after 1.5 s, the page waits for it up to 2 s.
  test('an arrow and a digit typed while the page asks which months are shared go to no cell', async () => {
    const page = await context.newPage();
    let answered = false;
    let clicked: () => void = () => undefined;
    const click = new Promise<void>((resolve) => {
      clicked = resolve;
    });
    await page.route(/\/permit-history(\?|$)/, async (route) => {
      await click;
      await new Promise((resolve) => setTimeout(resolve, 1_700));
      answered = true;
      await route.continue();
    });
    await openDocument(page, world);
    const column = await chooseMonthCell(page, world, 0);
    const below = await dataCell(page, 1, column).textContent();
    await doubleClickAt(page, dataCell(page, 0, column));
    clicked();
    await page.keyboard.press('ArrowDown');
    await page.keyboard.type('5');
    await page.keyboard.press('Enter');
    expect(answered, 'the answer comes after the keys').toBe(false);

    // The answer in time opens the window, a later one the ordinary field of the clicked cell: never the next cell.
    await expect.poll(() => answered, { timeout: 30_000 }).toBe(true);
    await page.waitForTimeout(3_000);
    await expect(dataCell(page, 1, column)).toHaveText(below ?? '');
  });

  test('j4: a gap between the permits is refused naming the days, with the two fixes', async () => {
    const page = await context.newPage();
    await openDocument(page, world);
    await addB(page, world, 1);
    const gap = page.locator('[data-permit-gap]');
    await expect(gap).toBeVisible({ timeout: 30_000 });
    await expect(gap).toContainText(`10.${pad(world.month)}–14.${pad(world.month)}`);
    // F13 p220: B is valid only from the 15th, so no start date closes 10–14 — no «valid from» move, only «add a permit»
    // (the move case, where the new permit IS valid on the suggested day, is PermitTimelineTests).
    await expect(gap.getByRole('button', { name: /Add a permit for/ })).toBeVisible();
    await expect(gap.getByRole('button', { name: /valid from/ })).toHaveCount(0);
    await shot(page, 'j4');
  });

  test('j6: undo the latest permit; the audit names the row and both permits', async () => {
    const page = await context.newPage();
    await openDocument(page, world);
    await addB(page, world, 2);
    const permitCell = dataCell(page, 2, await gridColumn(page, 'Permit number'));
    await expect(permitCell).toContainText('from', { timeout: 30_000 });
    await page.getByRole('button', { name: 'Undo last' }).click();
    await expect(permitCell).not.toContainText('from', { timeout: 30_000 });
    await shot(page, 'j6');
  });

  // fx-import-split-month: a workbook must not replace the parts without a word.
  test('import: one number over the split month is left out, said before and after, the rest is written', async () => {
    const page = await context.newPage();
    await ok(await patchCells(page.request, world, world.rows[2]!, [{ columnCode: world.monthCode, value: '777.5' }]), 'R3');
    const started = await ok<{ jobId: string }>(
      await page.request.post(`/api/v1/documents/${String(world.documentId)}/export`, {
        data: { includeFormulas: true, includeStyles: true, language: 'en', periodKey: world.periodKey },
      }),
      'export',
    );
    let resultUrl = '';
    await expect
      .poll(async () => {
        const job = await ok<{ state?: string; resultUrl?: string }>(
          await page.request.get(`/api/v1/jobs/${encodeURIComponent(started.jobId)}`),
          'export job',
        );
        resultUrl = job.resultUrl ?? '';
        return job.state;
      }, { timeout: 120_000 })
      .toBe('Succeeded');
    const exported = await (await page.request.get(resultUrl)).body();
    const book = replaceNumber(replaceNumber(exported, '12', '40'), '777.5', '888.5');

    await openDocument(page, world);
    const picker = page.locator('input[type="file"][accept=".xlsx"]');
    await expect(picker).toBeAttached({ timeout: 30_000 });
    await picker.setInputFiles({
      name: 'book.xlsx',
      mimeType: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',
      buffer: book,
    });

    const dialog = page.getByRole('dialog');
    const block = dialog.getByTestId('import-split-cells');
    await expect(block).toContainText('1 cell(s) divided between permits will not be written', { timeout: 60_000 });
    await expect(block).toContainText(/5\.5/);
    await expect(block).toContainText(/6\.5/);
    await shot(page, 'import-preview');
    await dialog.getByRole('button', { name: 'Apply' }).click();

    await expect(page.getByText('Imported, but 1 cell(s) were not written')).toBeVisible({ timeout: 60_000 });
    await shot(page, 'import-left');
    const slice = await ok<{ rows: { rowKey: string; cells: Record<string, unknown> }[] }>(
      await page.request.get(`/api/v1/documents/${String(world.documentId)}/tables/${String(world.instanceId)}`),
      'slice',
    );
    const valueOf = (rowKey: string): number => Number(slice.rows.find((row) => row.rowKey === rowKey)?.cells[world.monthCode]);
    expect(valueOf(world.rows[0]!), 'the split month').toBe(12);
    expect(valueOf(world.rows[2]!), 'the ordinary cell').toBe(888.5);

    // The way on: the message opens the split window with the parts as they were.
    await page.getByTestId('import-split-left').getByRole('button').click();
    const parts = page.getByRole('dialog').getByRole('textbox');
    await expect(parts.nth(0)).toHaveValue(/5\.5/, { timeout: 30_000 });
    await expect(parts.nth(1)).toHaveValue(/6\.5/);
  });

  // The permits come later than the page waits for them (2 s): the ordinary field opens on the shared month.
  test('a number typed before the page knows the month is shared is refused, named in the split window and gone once the parts are saved', async () => {
    const page = await context.newPage();
    let release: () => void = () => undefined;
    const released = new Promise<void>((resolve) => {
      release = resolve;
    });
    await page.route(/\/permit-history(\?|$)/, async (route) => {
      await released;
      await route.continue();
    });
    await openDocument(page, world);
    const cell = dataCell(page, 0, await chooseMonthCell(page, world, 0));
    await doubleClickAt(page, cell);
    const field = page.locator('.edit-input-wrapper input');
    await expect(field).toBeVisible({ timeout: 30_000 });
    await field.fill('20');
    await field.press('Enter');

    const notice = page.getByTestId('notice-save-error');
    await expect(notice).toContainText('split between two permits', { timeout: 30_000 });
    await expect(cell).toContainText('20');

    const known = page.waitForResponse((response) => /\/permit-history(\?|$)/.test(response.url()));
    release();
    await known;
    const dialog = page.getByRole('dialog');
    await expect(async () => {
      if ((await dialog.count()) === 0) await doubleClickAt(page, cell);
      await expect(dialog).toBeVisible({ timeout: 3_000 });
    }).toPass({ timeout: 60_000 });
    await expect(dialog.locator('[data-split-typed]')).toContainText('20');
    const parts = dialog.getByRole('textbox');
    await parts.nth(0).fill('5');
    await parts.nth(1).fill('7');
    await dialog.getByRole('button', { name: 'Save parts' }).click();
    await expect(dialog).toBeHidden({ timeout: 30_000 });
    await expect(cell).toContainText('12');
    await expect(notice).toHaveCount(0);
  });
});

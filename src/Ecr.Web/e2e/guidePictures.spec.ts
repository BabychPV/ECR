import { randomBytes } from 'node:crypto';
import { mkdirSync, writeFileSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type APIRequestContext, type APIResponse, type Browser, type BrowserContext, type Page } from '@playwright/test';
import { waitsForRecalculation } from './calcIdle';
import { openDocumentMore } from './documentMore';
import { GuideGraphPanel, serveGuideGraph, serveUnitsOfEditor } from './graphGuideWorld';
import { serveSourceIssues } from './issuesGuideWorld';
import { openNoticeDetails } from './notices';
import { overSeen, type SeenRow } from './seenCell';
import { serveGuideSources } from './sourcesGuideWorld';

/**
 * The pictures of the guide (`docs/user/guide/<language>/img/**`) that show documents, permits, people or the journal: taken from the stand,
 * whose data is invented, so that no picture of the public repository can show somebody's data. Same file names in en, ru and kz, 1366 px.
 *
 * To renew them: run the workflow `e2e-stand` on the branch with `grep` = «guide pictures», take `test-results/guide` from the artifact and
 * copy it over `docs/user/guide`. Labels come from the catalogue of the stand, not from this file: a renamed button needs no change here.
 *
 * One view is not here: the popover of the calculation state (`user/calc-status-popover`). The chip appears only when a calculation went
 * wrong or is out of date, and a document in that state would show it in every other picture too.
 *
 * ⛔ A view that cannot be opened is an error with its name, not a missing file: the guide would show an old picture for ever.
 */
test.describe.configure({ mode: 'default', timeout: 1_500_000, retries: 0 });

const Languages = ['en', 'ru', 'kz'] as const;
type Language = (typeof Languages)[number];

const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const Executor = { userName: 'e2e-operator', password: 'E2E-Oper8tor-Work-2026!' };
const OutputDirectory = path.resolve('test-results/guide');
const Size = { width: 1366, height: 900 };

interface World {
  readonly documentId: number;
  readonly year: number;
  readonly permitId: number;
}

type Texts = (key: string) => string;

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1200)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

async function postRetry(request: APIRequestContext, url: string, data: unknown, what: string): Promise<void> {
  for (let attempt = 0; attempt < 60; attempt += 1) {
    const response = await request.post(url, { data });
    if (response.status() !== 422 || !waitsForRecalculation(await response.text())) {
      await ok(response, what);

      return;
    }
    await new Promise((resolve) => setTimeout(resolve, 2_000));
  }
  throw new Error(`${what}: the document is still being recalculated`);
}

async function signedIn(browser: Browser, user: { userName: string; password: string }): Promise<BrowserContext> {
  const context = await browser.newContext({ viewport: Size, colorScheme: 'light' });
  await ok(await context.request.post('/api/v1/login/local', { data: user }), `sign-in ${user.userName}`);

  return context;
}

const names = (en: string, ru: string, kz: string): Record<Language, string> => ({ en, ru, kz });

const Months: readonly Record<Language, string>[] = [
  names('January', 'Январь', 'Қаңтар'), names('February', 'Февраль', 'Ақпан'), names('March', 'Март', 'Наурыз'), names('April', 'Апрель', 'Сәуір'),
  names('May', 'Май', 'Мамыр'), names('June', 'Июнь', 'Маусым'), names('July', 'Июль', 'Шілде'), names('August', 'Август', 'Тамыз'),
  names('September', 'Сентябрь', 'Қыркүйек'), names('October', 'Октябрь', 'Қазан'), names('November', 'Ноябрь', 'Қараша'), names('December', 'Декабрь', 'Желтоқсан'),
];

const Equipment = [
  { name: 'Boiler 1', type: 'Boiler', base: 12.4 }, { name: 'Boiler 2', type: 'Boiler', base: 11.8 }, { name: 'Generator 1', type: 'Generator', base: 5.2 },
  { name: 'Generator 2', type: 'Generator', base: 4.9 }, { name: 'Pump 1', type: 'Pump', base: 1.6 }, { name: 'Compressor 1', type: 'Compressor', base: 7.3 },
] as const;

async function arrangeDocument(request: APIRequestContext, stamp: string): Promise<{ documentId: number; year: number }> {
  const year = new Date().getUTCFullYear() - 1;
  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `GUIDE${stamp}`, nameL10n: names('Air emissions (example)', 'Выбросы в атмосферу (пример)', 'Ауаға шығарындылар (мысал)') } }),
    'template',
  );
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }),
    'version',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'layout');
  const sheets = [
    names('Stationary equipment', 'Стационарное оборудование', 'Стационарлық жабдық'),
    names('Mobile equipment', 'Передвижное оборудование', 'Жылжымалы жабдық'),
    names('Storage tanks', 'Резервуары', 'Резервуарлар'),
  ];
  const column = (header: Record<Language, string>, ordinal: number, dataType: 'String' | 'Decimal', month: number | null): Record<string, unknown> => ({
    headerL10n: header, ordinal, dataType, isRequired: false, isReadOnly: false, isHidden: false,
    precision: dataType === 'Decimal' ? 18 : null, scale: dataType === 'Decimal' ? 2 : null, defaultValue: null, displayFormat: null,
    lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null, ...(month === null ? {} : { isMonthColumn: true, monthNumber: month }),
  });
  for (const [index, sheet] of sheets.entries()) {
    const code = `S${String(index + 1)}`;
    await ok(await request.put(`${base}/sheets/${code}`, { data: { nameL10n: sheet, ordinal: index + 1, isMandatory: true, isVisible: true, sheetGroup: null } }), `sheet ${code}`);
    for (const part of index === 0 ? [1, 2] : [1]) {
      const table = await ok<{ id: number }>(
        await request.put(`${base}/sheets/${code}/tables/T${String(index + 1)}${String(part)}`, {
          data: {
            nameL10n: part === 1 ? names('Fuel burned, t', 'Сожжено топлива, т', 'Жағылған отын, т') : names('Operating time, h', 'Время работы, ч', 'Жұмыс уақыты, сағ'),
            ordinal: part, layoutKind: 'MonthsInColumns', rowMode: 'Dynamic', maxDynamicRows: 50,
          },
        }),
        'table',
      );
      const put = async (columnCode: string, data: Record<string, unknown>): Promise<void> => {
        await ok(await request.put(`${base}/tables/${String(table.id)}/columns/${columnCode}`, { data }), `column ${columnCode}`);
      };
      await put('NAME', column(names('Name', 'Наименование', 'Атауы'), 0, 'String', null));
      await put('TYPE', column(names('Type of equipment', 'Тип оборудования', 'Жабдық түрі'), 1, 'String', null));
      for (const [m, month] of Months.entries()) await put(`M${String(m + 1).padStart(2, '0')}`, column(month, m + 2, 'Decimal', m + 1));
    }
  }
  for (const [ordinal, [code, label]] of ([
    ['Area', names('Area', 'Участок', 'Учаске')], ['Division', names('Division', 'Подразделение', 'Бөлімше')], ['Contract', names('Contract', 'Договор', 'Шарт')],
  ] as const).entries()) {
    await ok(
      await request.put(`${base}/header-fields/${code}`, {
        data: { labelL10n: label, ordinal, dataType: 'String', isRequired: false, lookupRegistryDefId: null, lookupFilter: null, unitId: null, defaultValue: null },
      }),
      `header field ${code}`,
    );
  }
  await ok(await request.post(`${base}/publish`, { data: { reason: 'Pictures of the guide' } }), 'publish');

  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', { data: { code: `GUIDEP${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 } }),
    'policy',
  );
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy', code: `EXAMPLE${stamp.slice(-4)}`, nameL10n: names('Example project', 'Проект-пример', 'Мысал жоба'), periodKind: 'Monthly', timeZoneId: 'UTC',
        templateVersionId: version.versionId, periodPolicyId: policy.id, year,
      },
    }),
    'project',
  );
  await ok(await request.put(`/api/v1/projects/${String(project.projectId)}/window`, { data: { offsetDays: 3600, reason: 'Pictures of the guide' } }), 'project window');
  await ok(await request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'activation');
  const structure = await ok<{ sheets: { id: number }[] }>(await request.get(`${base}/structure`), 'structure');
  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', {
      data: {
        projectId: project.projectId, sheetDefIds: structure.sheets.map((s) => s.id), templateVersionId: version.versionId,
        name: names('Air emissions, North site', 'Выбросы, Северная площадка', 'Шығарындылар, Солтүстік алаң'),
      },
    }),
    'document',
  );
  const api = `/api/v1/documents/${String(document.documentId)}`;
  const anchor = year * 100 + 1;
  for (let m = 1; m <= 12; m += 1) await ok(await request.get(`${api}/tables?periodKey=${String(year * 100 + m)}`), `tables ${String(m)}`);

  const tables = await ok<{ tableInstanceId: number; tableCode: string }[]>(await request.get(`${api}/tables?periodKey=${String(anchor)}`), 'tables');
  for (const table of tables.filter((t) => t.tableCode === 'T11' || t.tableCode === 'T21')) {
    for (const item of Equipment) {
      await ok(await request.post(`${api}/rows`, { data: { tableInstanceId: table.tableInstanceId, rowKey: null } }), `row ${item.name}`);
    }
    const slice = await ok<{ rows: SeenRow[] }>(await request.get(`${api}/tables/${String(table.tableInstanceId)}`), 'rows');
    await ok(
      await request.patch(`${api}/cells`, {
        data: {
          tableInstanceId: table.tableInstanceId, periodKey: anchor, origin: 'UserEdit',
          rows: slice.rows.slice(0, Equipment.length).map((row, i) => ({
            rowKey: row.rowKey, baseVersion: row.rowVersion,
            cells: [
              { columnCode: 'NAME', value: Equipment[i]?.name }, { columnCode: 'TYPE', value: Equipment[i]?.type },
              ...[1, 2, 3, 4].map((m) => ({ columnCode: `M0${String(m)}`, value: ((Equipment[i]?.base ?? 1) * (1 + m / 20)).toFixed(2) })),
            ].map((cell) => overSeen(row, { ...cell, isEmpty: false })),
          })),
        },
      }),
      'values',
    );
  }
  const header = await ok<{ version: string }>(await request.get(`${api}/header`), 'header');
  await ok(
    await request.patch(`${api}/header`, {
      data: {
        baseVersion: header.version,
        fields: [{ code: 'Area', isEmpty: false, value: 'North site' }, { code: 'Division', isEmpty: false, value: 'Energy section' }, { code: 'Contract', isEmpty: false, value: 'EX-001' }],
      },
    }),
    'header values',
  );
  // January approved, February waits for the decision, March was sent back, the rest is a draft.
  const sheetDefId = structure.sheets[0]?.id ?? 0;
  for (const m of [1, 2, 3]) await postRetry(request, `${api}/submit`, { sheetDefId, periodKey: year * 100 + m }, `submit ${String(m)}`);
  await postRetry(request, `${api}/approve`, { sheetDefId, periodKey: year * 100 + 1, approved: true, reason: null }, 'approve January');
  await postRetry(request, `${api}/approve`, { sheetDefId, periodKey: year * 100 + 3, approved: false, reason: 'Please check the fuel of Generator 2' }, 'return March');

  return { documentId: document.documentId, year };
}

async function arrangePermits(request: APIRequestContext, stamp: string): Promise<number> {
  const code = `EXW${stamp.slice(-6)}`.toUpperCase();
  const created = await ok<{ rowVersion: string; nameL10n: unknown }>(
    await request.post('/api/v1/permit-types', { data: { code, category: 'Water', nameL10n: names('Water use (example)', 'Водопользование (пример)', 'Су пайдалану (мысал)') } }),
    'permit type',
  );
  const replaced = await ok<{ rowVersion: string }>(
    await request.put(`/api/v1/permit-types/${code}`, {
      data: {
        category: 'Water', nameL10n: created.nameL10n, rowVersion: created.rowVersion, rules: [],
        tables: [{
          code: 'Limits', nameL10n: names('Limits', 'Лимиты', 'Лимиттер'), order: 1, rules: [],
          columns: [{
            code: 'Name', nameL10n: { en: 'Name' }, dataType: 'String', unitId: null, required: true, key: true, group: null, precision: null,
            scale: null, listScope: null, listRegistryCode: null, siblingTableCode: null, choices: null, order: 1,
          }],
        }],
      },
    }),
    'permit type table',
  );
  await ok(await request.post(`/api/v1/permit-types/${code}/publish`, { data: { reason: 'Pictures of the guide', rowVersion: replaced.rowVersion } }), 'publish permit type');
  const year = new Date().getUTCFullYear();
  let first = 0;
  for (const [index, location] of ['North site', 'South site', 'River pump station'].entries()) {
    const permit = await ok<{ id: number }>(
      await request.post('/api/v1/permits', {
        data: {
          typeCode: code, number: `EX-${String(year)}-00${String(index + 1)}`, location, issueDate: `${String(year)}-01-01`, validFrom: `${String(year)}-01-01`,
          validTo: `${String(year + index + 1)}-01-01`, reportingFlags: { form300: false, form301: false, form302: false, tox: false },
        },
      }),
      `permit ${String(index + 1)}`,
    );
    if (index < 2) await ok(await request.post(`/api/v1/permits/${String(permit.id)}/activate`), 'permit activation');
    first = first === 0 ? permit.id : first;
  }

  return first;
}

async function setLanguage(context: BrowserContext, language: Language | null): Promise<void> {
  const response = language === null
    ? await context.request.delete('/api/v1/me/preferences/language')
    : await context.request.put('/api/v1/me/preferences/language', { data: JSON.stringify(language), headers: { 'Content-Type': 'application/json' } });
  expect([200, 204, 404], `language: ${String(response.status())}`).toContain(response.status());
}

/** The labels of the screen in the language, read as the application reads them. */
async function textsOf(context: BrowserContext, language: Language): Promise<Texts> {
  const catalogue: Record<string, string> = {};
  for (const lang of ['en', language]) {
    for (const scope of ['public', 'private']) {
      const body = await ok<{ strings?: Record<string, string> }>(await context.request.get(`/api/v1/ui-strings/${lang}?scope=${scope}`), `texts ${lang}`);
      Object.assign(catalogue, body.strings ?? {});
    }
  }
  expect(Object.keys(catalogue).length, 'the catalogue of labels is empty').toBeGreaterThan(500);

  return (key) => catalogue[key] ?? key;
}

interface Box { readonly x: number; readonly y: number; readonly width: number; readonly height: number }

/** What of the page is taken: so many pixels from its top, or a box measured when the view is open; without it the whole window. */
type Part = number | (() => Promise<Box>);

/** WebP, as the guide keeps its pictures: Playwright writes PNG only, the browser itself can write the other. */
async function save(page: Page, language: Language, name: string, part?: Part): Promise<void> {
  await page.waitForTimeout(700);
  const clip = typeof part === 'function' ? await part() : part === undefined ? undefined : { x: 0, y: 0, width: Size.width, height: part };
  const png = await page.screenshot({ type: 'png', animations: 'disabled', ...(clip === undefined ? {} : { clip }) });
  const webp = await page.evaluate(async (data) => {
    const image = new Image();
    image.src = `data:image/png;base64,${data}`;
    await image.decode();
    const canvas = document.createElement('canvas');
    canvas.width = image.naturalWidth;
    canvas.height = image.naturalHeight;
    canvas.getContext('2d')?.drawImage(image, 0, 0);
    return canvas.toDataURL('image/webp', 0.86).split(',')[1] ?? '';
  }, png.toString('base64'));
  const file = path.join(OutputDirectory, language, 'img', `${name}.webp`);
  mkdirSync(path.dirname(file), { recursive: true });
  writeFileSync(file, Buffer.from(webp, 'base64'));
}

const reasonOf = (error: unknown): string => (error instanceof Error ? error.message : String(error)).split('\n').slice(0, 5).join(' ').slice(0, 480);

let world: World;
const missing: string[] = [];

/** One picture; a view that did not open is remembered with its reason, the others are still taken. */
async function view(page: Page, language: Language, picture: string | readonly string[], open: () => Promise<void>, part?: Part): Promise<void> {
  const files = typeof picture === 'string' ? [picture] : picture;
  try {
    await open();
    for (const file of files) await save(page, language, file, part);
  } catch (error) {
    missing.push(`${language} ${files.join(', ')}: ${reasonOf(error)}`);
    // What the page shows instead, for the next try; it is not a picture of the guide.
    mkdirSync(path.join(OutputDirectory, 'failed'), { recursive: true });
    await page.screenshot({ path: path.join(OutputDirectory, 'failed', `${language}-${path.basename(files[0] ?? 'view')}.png`) }).catch(() => undefined);
  }
}

async function openDocument(page: Page, month: number): Promise<void> {
  const key = String(world.year * 100 + month);
  await page.goto(`/documents/${String(world.documentId)}?periodKey=${key}`);
  await expect(page.locator('revo-grid').first()).toBeVisible({ timeout: 90_000 });
  await expect(page.getByTestId('document-actions-pending')).toHaveCount(0, { timeout: 60_000 });
  const inStrip = page.getByTestId('document-month-strip').locator(`[data-action-month="${key}"]`);
  await inStrip.click();
  await expect(page.getByTestId('document-head-month')).toHaveAttribute('data-period-key', key, { timeout: 30_000 });
  await expect(page.getByTestId('document-actions-pending')).toHaveCount(0, { timeout: 60_000 });
}

const short = { timeout: 20_000 };

test.beforeAll(async ({ browser }) => {
  test.setTimeout(420_000);
  const admin = await signedIn(browser, Admin);
  try {
    const stamp = `${String(Date.now()).slice(-7)}${randomBytes(2).toString('hex')}`;
    const document = await arrangeDocument(admin.request, stamp);
    world = { ...document, permitId: 0 };
    // Each of these serves only some of the pictures: without it those are missing by name, the others are taken.
    const prepare = async (what: string, work: () => Promise<void>): Promise<void> => {
      try {
        await work();
      } catch (error) {
        missing.push(`preparation, ${what}: ${reasonOf(error)}`);
      }
    };
    await prepare('permits', async () => { world = { ...world, permitId: await arrangePermits(admin.request, stamp) }; });
    await prepare('gas streams', async () => {
      for (const [index, name] of ['Fuel gas, North site', 'Flare gas, North site', 'Sour gas, South site'].entries()) {
        const stream = { name, number: `EX-${String(index + 1)}`, group: null, hidden: false, hmbDoc: null, isHmb: false, isOnshore: true, isSour: index === 2 };
        await ok(await admin.request.post('/api/v1/gas-composition/streams', { data: stream }), `gas stream ${name}`);
      }
    });
    await prepare('assignments', async () => {
      const api = `/api/v1/documents/${String(world.documentId)}/edit-assignments`;
      const found = await ok<{ items: { userId: number }[] }>(await admin.request.get(`${api}/candidates?q=${encodeURIComponent('E2E operator')}`), 'candidates');
      for (const m of [4, 5]) {
        await ok(
          await admin.request.post(api, { data: { slice: { monthNumber: m }, recipientUserIds: found.items.slice(0, 1).map((f) => f.userId), isExclusive: true } }),
          `assignment ${String(m)}`,
        );
      }
    });
  } finally {
    await admin.close();
  }
});

for (const language of Languages) {
  test(`guide pictures: documents, permits, administration (${language})`, async ({ browser }) => {
    const context = await signedIn(browser, Admin);
    const page = await context.newPage();
    try {
      await setLanguage(context, language);
      const t = await textsOf(context, language);
      const take = (picture: string | readonly string[], open: () => Promise<void>, part?: Part): Promise<void> => view(page, language, picture, open, part);
      const close = async (): Promise<void> => {
        await page.keyboard.press('Escape');
        await page.waitForTimeout(300);
      };
      const more = async (item: () => ReturnType<Page['getByRole']> | ReturnType<Page['locator']>): Promise<void> => {
        await openDocumentMore(page);
        await item().click(short);
      };

      await openDocument(page, 2);
      await take('user/document', async () => { await expect(page.getByTestId('document-approve').first()).toBeVisible(short); });
      await take('user/approve-dialog', async () => {
        await page.getByTestId('document-approve').first().click(short);
        await expect(page.getByRole('dialog').last()).toBeVisible(short);
      });
      await openDocument(page, 2);
      await take('user/reject-dialog', async () => {
        await page.getByTestId('document-reject').first().click(short);
        await expect(page.getByRole('dialog').last()).toBeVisible(short);
      });
      await openDocument(page, 6);
      await take('user/submit-dialog', async () => {
        await page.getByTestId('document-submit').first().click(short);
        await expect(page.getByRole('dialog').last()).toBeVisible(short);
      });
      await openDocument(page, 6);
      await take('user/document-more-menu', async () => { await openDocumentMore(page); });
      // The strip of months and the status line: only the head of the document, otherwise nobody sees which part is meant.
      await openDocument(page, 6);
      await take('user/month-picker', async () => { await expect(page.getByTestId('document-month-strip')).toBeVisible(short); }, 300);
      await openDocument(page, 2);
      await take('user/document-history', async () => {
        await more(() => page.locator('[data-document-log="history"]'));
        await expect(page.getByTestId('workflow-history')).toBeVisible(short);
      });
      await openDocument(page, 2);
      await take('user/document-compare-versions', async () => {
        await more(() => page.locator('[data-document-log="compare"]'));
        await expect(page.getByRole('dialog').last()).toBeVisible(short);
      });
      await openDocument(page, 2);
      await take('user/document-header-expanded', async () => {
        await page.getByTestId('document-header-toggle').click(short);
        await expect(page.getByTestId('document-header-toggle')).toHaveAttribute('aria-expanded', 'true', short);
        await expect(page.locator('input:visible').first()).toBeVisible(short);
      });
      await openDocument(page, 2);
      await take('user/discussion-panel', async () => { await page.locator('[data-discussion-trigger]').click(short); });
      await openDocument(page, 2);
      await take('user/inspector-info-tab', async () => {
        await page.locator('[data-inspector-issues]').click(short);
        await page.getByRole('tab', { name: t('inspector.tabInfo') }).click(short);
      });
      await openDocument(page, 2);
      await take('user/shortcuts-dialog', async () => { await page.getByRole('button', { name: t('grid.keys.help') }).first().click(short); });
      await openDocument(page, 2);
      await take('user/view-menu', async () => {
        await page.locator('[data-grid-view-menu]').first().click(short);
        await expect(page.locator('[data-grid-view-dropdown]')).toBeVisible(short);
      });
      await openDocument(page, 2);
      await take('user/all-sheets-list', async () => {
        await page.getByTestId('sheet-all').click(short);
        await expect(page.getByRole('menuitem').first()).toBeVisible(short);
      });
      await openDocument(page, 2);
      await take('user/table-navigator', async () => {
        const rail = page.getByTestId('table-navigator-rail-btn');
        if (await rail.isVisible()) await rail.click(short);
        await expect(page.getByTestId('table-navigator-hide')).toBeVisible(short);
      });

      // Edit access: the drawer and its windows.
      const drawer = page.locator('[data-panel="edit-assignments"] [role="dialog"]');
      const openAccess = async (): Promise<void> => {
        await openDocument(page, 4);
        await more(() => page.getByRole('menuitem', { name: t('editAssign.menu') }));
        await expect(drawer).toBeVisible(short);
        await expect(page.getByTestId('edit-assignments-months')).toBeVisible(short);
      };
      await take('user/edit-access-drawer', openAccess);
      await take('user/edit-access-row-menu', async () => {
        await page.getByTestId('edit-assignments-months').locator('button[aria-haspopup="menu"]').first().click(short);
        await expect(page.getByRole('menuitem').first()).toBeVisible(short);
      });
      await close();
      await take('user/edit-access-people', async () => {
        await drawer.getByText(t('editAssign.view.people'), { exact: true }).click(short);
        await expect(page.getByTestId('edit-assignments-people')).toBeVisible(short);
      });
      await take('user/edit-access-handoff-month', async () => {
        await openAccess();
        await drawer.getByRole('button', { name: t('editAssign.assign') }).click(short);
        await expect(page.getByTestId('wizard-step-body')).toBeVisible(short);
      });
      await take('user/edit-access-add-participant', async () => {
        await openAccess();
        await page.getByTestId('add-participant').click(short);
        await expect(page.getByTestId('participant-modal')).toBeVisible(short);
      });
      await take('user/edit-access-transfer-owner', async () => {
        await openAccess();
        await page.getByTestId('transfer-owner').click(short);
        await expect(page.getByTestId('owner-transfer-modal')).toBeVisible(short);
      });

      // Permits, gas composition, journal, people.
      const table = async (address: string): Promise<void> => {
        await page.goto(address);
        await expect(page.getByRole('heading').first()).toBeVisible({ timeout: 60_000 });
        await expect(page.locator('table tbody tr').first()).toBeVisible({ timeout: 60_000 });
      };
      await take(['user/admin_permits', 'admin/admin_permits', 'admin-howto/a11-permits-list'], async () => { await table('/admin/permits'); });
      await take(['admin/permit-card', 'admin-howto/a11-permit-card'], async () => {
        await page.goto(`/admin/permits/${String(world.permitId)}`);
        await expect(page.getByRole('tab').first()).toBeVisible({ timeout: 60_000 });
        await expect(page.getByRole('heading', { name: /EX-/ }).first()).toBeVisible(short);
      });
      await take(['admin/admin_gas-composition', 'admin-howto/a11-gas-list'], async () => {
        await page.goto('/admin/gas-composition');
        await expect(page.getByText('Fuel gas, North site').first()).toBeVisible({ timeout: 60_000 });
      });
      await take('admin-howto/a11-gas-new-dialog', async () => {
        await page.getByRole('button', { name: t('gasComposition.newStream') }).first().click(short);
        await expect(page.getByRole('dialog').last().getByRole('textbox').first()).toBeVisible(short);
      });
      await take(['admin/admin_audit', 'admin-howto/a14-audit'], async () => { await table('/admin/audit'); });
      await take('admin/security-users', async () => {
        await page.goto('/admin/security');
        await page.getByRole('tab', { name: t('security.users'), exact: true }).click({ timeout: 60_000 });
        await expect(page.locator('table tbody tr').first()).toBeVisible({ timeout: 60_000 });
      });
    } finally {
      await setLanguage(context, null);
      await context.close();
    }
  });

  test(`guide pictures: the status line, the cell markers and the issues (${language})`, async ({ browser }) => {
    const context = await signedIn(browser, Admin);
    const page = await context.newPage();
    try {
      await setLanguage(context, language);
      const t = await textsOf(context, language);
      await openDocument(page, 2);
      // Only the strip of months and the line under it: in a picture of the page nobody sees who submitted.
      await view(page, language, 'user/submit-info-popover', async () => { await expect(page.getByTestId('document-status')).toContainText('E2E', short); }, async () => {
        const strip = await page.getByTestId('document-month-strip').boundingBox();
        const line = await page.getByTestId('document-toolbar').boundingBox();
        if (strip === null || line === null) throw new Error('the strip of months or the status line is not on the page');
        const x = Math.min(strip.x, line.x) - 5;

        // To the edge of the window, otherwise a text is cut in the middle; the frame of the chosen month is 4 px wide.
        return { x, y: strip.y - 5, width: Size.width - x, height: line.y + line.height - strip.y + 10 };
      });
      await view(page, language, 'user/cell-legend', async () => {
        // The whole list of the markers is higher than the window of the other pictures.
        await page.setViewportSize({ width: Size.width, height: 1_250 });
        await page.locator('[data-grid-legend]').first().click(short);
        const list = page.getByRole('dialog', { name: t('grid.legend.title') });
        await expect(list).toBeVisible(short);
        const box = await list.boundingBox();
        expect(box === null ? 0 : box.y + box.height, 'the list of the markers is cut').toBeLessThan(1_250);
      });
      await page.setViewportSize(Size);
      await serveSourceIssues(page, context.request, world.documentId, world.year);
      await openDocument(page, 6);
      await view(page, language, 'user/issues-panel', async () => {
        await page.locator('[data-inspector-issues]').click(short);
        const scope = page.getByTestId('issues-scope');
        if (await scope.isVisible()) await scope.locator('label').last().click(short);
        await expect(page.locator('[data-inspector-issues-list]')).toContainText('HSE400', short);
      });
    } finally {
      await setLanguage(context, null);
      await context.close();
    }
  });

  test(`guide pictures: the Sources page (${language})`, async ({ browser }) => {
    const context = await signedIn(browser, Admin);
    const page = await context.newPage();
    try {
      await setLanguage(context, language);
      await serveGuideSources(page, language);
      const take = (picture: string, address: string, rows: number): Promise<void> =>
        view(page, language, picture, async () => {
          await page.goto(address);
          await expect(page.locator('[data-connection-entity]')).toHaveCount(rows, { timeout: 60_000 });
          await page.waitForLoadState('networkidle');
        });
      await take('admin/admin_sources', '/admin/sources', 7);
      await take('admin-howto/a12-sources', '/admin/sources?panel=PI_MAIN', 4);
    } finally {
      await setLanguage(context, null);
      await context.close();
    }
  });

  test(`guide pictures: the dependency graph and the units (${language})`, async ({ browser }) => {
    const context = await signedIn(browser, Admin);
    const page = await context.newPage();
    try {
      await setLanguage(context, language);
      await serveGuideGraph(page);
      await view(page, language, ['admin/dependency-graph', 'admin-howto/a12-dependency-graph'], async () => {
        await page.goto('/admin/dependency-graph');
        await expect(page.locator('[data-template-id]')).toHaveCount(4, { timeout: 60_000 });
      });
      await view(page, language, 'admin/dependency-graph-proof', async () => {
        await page.goto(`/admin/dependency-graph?panel=${GuideGraphPanel}`);
        await expect(page.locator('details')).toBeVisible({ timeout: 60_000 });
        if (!(await page.locator('details li').first().isVisible())) await page.locator('details summary').click();
        await expect(page.locator('details li')).toHaveCount(3);
      });
      const units = async (): Promise<void> => {
        await page.goto('/admin/units');
        await expect(page.locator('table tbody tr').nth(5)).toBeVisible({ timeout: 60_000 });
      };
      await view(page, language, 'user/admin_units', units);
      await serveUnitsOfEditor(page);
      await view(page, language, 'admin/admin_units', async () => {
        await units();
        // The columns of a reader are five.
        await expect(page.locator('table thead th')).toHaveCount(6);
      });
    } finally {
      await setLanguage(context, null);
      await context.close();
    }
  });

  test(`guide pictures: the executor (${language})`, async ({ browser }) => {
    const context = await signedIn(browser, Executor);
    const page = await context.newPage();
    try {
      await setLanguage(context, language);
      const t = await textsOf(context, language);
      await view(page, language, 'user/worker-document', async () => {
        await page.goto(`/documents/${String(world.documentId)}?periodKey=${String(world.year * 100 + 4)}`);
        await expect(page.locator('revo-grid').first()).toBeVisible({ timeout: 90_000 });
      });
      await view(page, language, 'user/worker-assigned-details', async () => {
        await openNoticeDetails(page, 'notice-executor');
        await expect(page.getByTestId('executor-strip')).toBeVisible(short);
      });
      await view(page, language, 'user/worker-my-tasks', async () => {
        await page.goto('/');
        await page.getByRole('button', { name: t('jobs.myTasks') }).first().click(short);
        await expect(page.getByRole('dialog').last()).toBeVisible(short);
      });
    } finally {
      await setLanguage(context, null);
      await context.close();
    }
  });
}

test('guide pictures: every view was taken', () => {
  mkdirSync(OutputDirectory, { recursive: true });
  writeFileSync(path.join(OutputDirectory, 'missing.txt'), missing.join('\n'));
  expect(missing, `views without a picture:\n${missing.join('\n')}`).toEqual([]);
});

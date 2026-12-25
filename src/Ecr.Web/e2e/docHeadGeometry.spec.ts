import { randomBytes } from 'node:crypto';
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type APIRequestContext, type APIResponse, type Browser, type BrowserContext, type Page } from '@playwright/test';
import { headClipped } from './headFit';
import { waitsForRecalculation } from './calcIdle';

/**
 * ✎ doc-header-redesign AC-0 / AC-4 / AC-5 (картка `doc-header-redesign`, макет v5; людина 09.12: «при перемиканні місяців не має
 * нічого дергатися коли додаються кнопки») на РЕАЛЬНОМУ стенді (workflow `e2e-stand`, `grep: docHeadGeometry`).
 *
 * Документ «рік» (`YearWithMonthColumns`, минулий рік — усі місяці відкриті), стани місяців: січень — затверджено, лютий —
 * подано, березень — повернуто, квітень–грудень — чернетка. Дві ролі:
 *  - погоджувач (`e2e-admin`: `Document.ApproveAny`, `Document.Reopen`, подає теж);
 *  - власник (новий користувач, грант `Submit` на проєкт, без права погодження).
 * На 1366×768 і 1600×900 перемикання всіх 12 місяців смужкою: блок дій (x, y, ширина, висота), ряд 2 (`document-toolbar`) і верх сітки
 * зсуваються ≤ 1 px (✎ doc-head-a2: макет A″ — «Next step»/факти/легенди більше немає); кнопки міняються лише ВСЕРЕДИНІ блоку. Висота шапки (верх рядка дій → верх сітки) — у виводі (AC-4).
 * Знімки (1366/1600 × light/dark) — у `DOCWF_SHOTS` або `test-results/doc-head-shots` (артефакт workflow).
 *
 * ⛔ Без стенда файл ПАДАЄ (вхід/запити до API), а не пропускається (honesty-guard).
 */
test.describe.configure({ mode: 'serial', timeout: 600_000 });

const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const OwnerPassword = 'E2E-Head0wner-Work-2026!';
const OwnerIssued = 'E2E-Head0wner-2026!';
const Widths = [
  { width: 1366, height: 768 },
  { width: 1600, height: 900 },
] as const;
/** F83: the actions of a monthly document name the month: measured with the longest name (September, Сентябрь, Желтоқсан). */
const LongestMonth = { en: 9, ru: 9, kz: 12 } as const;
const ShotsDir = process.env['DOCWF_SHOTS'] ?? 'test-results/doc-head-shots';

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

function column(ordinal: number, header: string, dataType: 'String' | 'Decimal', month: number | null): Record<string, unknown> {
  return {
    headerL10n: { en: header },
    ordinal,
    dataType,
    isRequired: false,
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
  readonly anchor: number;
  readonly year: number;
  readonly sheetDefId: number;
  readonly projectId: number;
  readonly ownerUserName: string;
  /** ✎ рев'ю #1083: місячний документ того ж року — лютий поданий, березень — чернетка. */
  readonly monthlyDocumentId: number;
}

async function signedIn(browser: Browser, userName: string, password: string): Promise<BrowserContext> {
  const context = await browser.newContext();
  const login = await context.request.post('/api/v1/login/local', { data: { userName, password } });
  expect(login.ok(), `вхід ${userName}: ${String(login.status())}`).toBe(true);

  return context;
}

const HeaderValues: Record<string, string> = {
  Area: 'Island Northern Terminal Extension Block 7',
  Facility: 'Stationary Equipment Compressor Station Alpha',
  Unit: 'Gas Processing Unit 12',
};

/** Довгі значення шапки (після подань: збереження шапки ставить документ на перерахунок, а він блокує подання). */
async function fillHeader(request: APIRequestContext, documentId: number): Promise<void> {
  const header = await ok<{ version: string }>(await request.get(`/api/v1/documents/${String(documentId)}/header`), 'шапка');
  await ok(
    await request.patch(`/api/v1/documents/${String(documentId)}/header`, {
      data: { fields: Object.entries(HeaderValues).map(([code, value]) => ({ code, isEmpty: false, value })), baseVersion: header.version },
    }),
    'значення шапки',
  );
}

/** Подання/затвердження: збереження шапки ставить документ на перерахунок, а той блокує подання («try again in a minute») - чекаємо. */
async function postRetry(request: APIRequestContext, url: string, data: unknown, what: string): Promise<void> {
  for (let attempt = 0; attempt < 60; attempt += 1) {
    const response = await request.post(url, { data });
    if (response.status() !== 422 || !waitsForRecalculation(await response.text())) {
      await ok(response, what);

      return;
    }
    await new Promise((resolve) => setTimeout(resolve, 2_000));
  }
  throw new Error(`${what}: документ усе ще перераховується`);
}

/** Шаблон (рік — `YearWithMonthColumns`, інакше місячний), проєкт минулого року, документ; таблиці всіх 12 місяців створено. */
async function arrangeDocument(
  request: APIRequestContext,
  stamp: string,
  year: number,
  yearly: boolean,
): Promise<{ documentId: number; projectId: number; sheetDefId: number }> {

  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2EHead${yearly ? 'Y' : 'M'}${stamp}`, nameL10n: { en: `E2E doc head ${stamp}` } } }),
    'шаблон',
  );
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }),
    'версія',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  if (yearly) await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'розкладка «рік»');
  await ok(
    await request.put(`${base}/sheets/S1`, { data: { nameL10n: { en: 'Year sheet' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }),
    'аркуш S1',
  );
  const table = await ok<{ id: number }>(
    await request.put(`${base}/sheets/S1/tables/T1`, {
      data: {
        nameL10n: { en: yearly ? 'Year table' : 'Month table' },
        ordinal: 0,
        layoutKind: yearly ? 'MonthsInColumns' : 'Static',
        rowMode: 'Dynamic',
        maxDynamicRows: 20,
      },
    }),
    'таблиця T1',
  );
  const columns: [string, Record<string, unknown>][] = yearly
    ? [
        ['NAME', column(0, 'Name', 'String', null)],
        ...Array.from({ length: 12 }, (_, i): [string, Record<string, unknown>] => [
          `M${String(i + 1).padStart(2, '0')}`,
          column(i + 1, `Month ${String(i + 1).padStart(2, '0')}`, 'Decimal', i + 1),
        ]),
      ]
    : [
        ['NAME', column(0, 'Name', 'String', null)],
        ['VAL', column(1, 'Value', 'Decimal', null)],
      ];
  for (const [code, body] of columns) {
    await ok(await request.put(`${base}/tables/${String(table.id)}/columns/${code}`, { data: body }), `стовпець T1.${code}`);
  }
  // ✎ fx-doc-header-overlap: довгий підсумок згорнутої шапки («Document header · Area Island …») - випадок людини (live b62).
  const headerValues = HeaderValues;
  let headerOrdinal = 0;
  for (const code of Object.keys(headerValues)) {
    await ok(
      await request.put(`${base}/header-fields/${code}`, {
        data: { labelL10n: { en: code }, ordinal: headerOrdinal, dataType: 'String', isRequired: false, lookupRegistryDefId: null, lookupFilter: null, unitId: null, defaultValue: null },
      }),
      `поле шапки ${code}`,
    );
    headerOrdinal += 1;
  }
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: геометрія шапки документа' } }), 'публікація');

  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', {
      data: { code: `E2EHeadP${yearly ? 'Y' : 'M'}${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 },
    }),
    'політика періодів',
  );
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy',
        code: `E2EHeadPrj${yearly ? 'Y' : 'M'}${stamp}`, nameL10n: { en: `E2E doc head ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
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

  const structure = await ok<{ sheets: { id: number; code: string }[] }>(await request.get(`${base}/structure`), 'структура');
  const sheetDefId = structure.sheets.find((s) => s.code === 'S1')?.id ?? 0;
  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', {
      data: { projectId: project.projectId, sheetDefIds: structure.sheets.map((s) => s.id), templateVersionId: version.versionId },
    }),
    'документ',
  );
  await fillHeader(request, document.documentId);
  for (let m = 1; m <= 12; m += 1) {
    await ok(await request.get(`/api/v1/documents/${String(document.documentId)}/tables?periodKey=${String(year * 100 + m)}`), `таблиці ${String(m)}`);
  }

  return { documentId: document.documentId, projectId: project.projectId, sheetDefId };
}

/**
 * Документ «рік»: Jan — Approved, Feb — Submitted, Mar — Rejected, решта — Draft. ✎ рев'ю #1083: і місячний документ —
 * лютий поданий (погоджувач бачить «Return for edits: <місяць>» + «Approve: <місяць>»), березень — чернетка (власник).
 */
async function arrange(browser: Browser, request: APIRequestContext): Promise<Arranged> {
  const stamp = `${String(Date.now())}${randomBytes(2).toString('hex')}`;
  const year = new Date().getUTCFullYear() - 1;
  const yearDoc = await arrangeDocument(request, stamp, year, true);
  const monthDoc = await arrangeDocument(request, stamp, year, false);
  const document = { documentId: yearDoc.documentId };
  const project = { projectId: yearDoc.projectId };
  const sheetDefId = yearDoc.sheetDefId;
  for (const m of [1, 2, 9, 12]) {
    await postRetry(request, `/api/v1/documents/${String(monthDoc.documentId)}/submit`, { sheetDefId: monthDoc.sheetDefId, periodKey: year * 100 + m }, `подання місячного документа ${String(m)}`);
  }
  const docApi = `/api/v1/documents/${String(document.documentId)}`;

  // Стани місяців: Jan — Approved, Feb — Submitted, Mar — Rejected (повернуто з причиною).
  for (const m of [1, 2, 3]) {
    await postRetry(request, `${docApi}/submit`, { sheetDefId, periodKey: year * 100 + m }, `подання ${String(m)}`);
  }
  await postRetry(request, `${docApi}/approve`, { sheetDefId, periodKey: year * 100 + 1, approved: true, reason: null }, 'затвердження січня');
  await postRetry(request, `${docApi}/approve`, { sheetDefId, periodKey: year * 100 + 3, approved: false, reason: 'e2e: виправити березень' }, 'повернення березня');

  // Власник: роль без права погодження, грант `Submit` на цей проєкт.
  const roleCode = `E2EHeadOwner${stamp}`;
  const role = await ok<{ roleId: number }>(
    await request.post('/api/v1/roles', { data: { code: roleCode, nameL10n: { en: 'E2E doc head owner' }, permissionCodes: ['Document.View', 'Document.Create'] } }),
    'роль власника',
  );
  const current = await request.get(`/api/v1/roles/${String(role.roleId)}/grants`);
  const etag = current.headers()['etag'];
  if (etag === undefined) throw new Error('GET /roles/{id}/grants returned no ETag');
  await ok(
    await request.put(`/api/v1/roles/${String(role.roleId)}/grants`, {
      headers: { 'If-Match': etag },
      data: {
        grants: [project.projectId, monthDoc.projectId].map((resourceId) => ({ resourceKind: 'Project', resourceId, level: 'Submit', isDeny: false })),
      },
    }),
    'грант власника',
  );
  const ownerUserName = `e2e-head-${stamp.toLowerCase()}`;
  await ok(
    await request.post('/api/v1/users', {
      data: { userName: ownerUserName, provider: 'Local', sid: null, displayName: 'E2E head owner', initialPassword: OwnerIssued, roleCodes: [roleCode] },
    }),
    'користувач-власник',
  );
  const first = await signedIn(browser, ownerUserName, OwnerIssued);
  try {
    await ok(await first.request.post('/api/v1/auth/change-password', { data: { currentPassword: OwnerIssued, newPassword: OwnerPassword } }), 'пароль власника');
  } finally {
    await first.close();
  }

  return {
    documentId: document.documentId,
    anchor: year * 100 + 1,
    year,
    sheetDefId,
    projectId: project.projectId,
    ownerUserName,
    monthlyDocumentId: monthDoc.documentId,
  };
}

interface Box {
  readonly x: number;
  readonly y: number;
  readonly width: number;
  readonly height: number;
}

async function boxOf(page: Page, testId: string): Promise<Box> {
  const box = await page.getByTestId(testId).first().boundingBox();
  if (box === null) throw new Error(`${testId}: немає на екрані`);

  return box;
}

const gridTop = async (page: Page): Promise<number> => (await page.locator('revo-grid').first().boundingBox())?.y ?? Number.NaN;

const spread = (values: readonly number[]): number => Math.max(...values) - Math.min(...values);

/**
 * ✎ рев'ю #1083: жодна дія шапки не обрізана — для КОЖНОЇ кнопки/посилання блоку дій і місця кнопок інспектора: прямокутник
 * усередині свого блоку й вікна, а підпис (кнопка й нащадки з `overflow` ≠ visible) не ширший за видиму частину. Повертає
 * перелік проблем (порожній — усе видно).
 */
async function clippedActions(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const problems: string[] = [];
    const viewport = document.documentElement.clientWidth;
    const blocks: [string, Element | null][] = [
      ['actions', document.querySelector('[data-testid="document-actions"]')],
      ['inspector', document.querySelector('[data-testid="document-head-tools"] .ecr-head-tools-inspector')],
    ];
    for (const [name, block] of blocks) {
      if (block === null) continue;
      const outer = block.getBoundingClientRect();
      if (outer.left < -0.5 || outer.right > viewport + 0.5) problems.push(`${name}: блок поза вікном`);
      for (const element of Array.from(block.querySelectorAll('button, a'))) {
        const rect = element.getBoundingClientRect();
        if (rect.width === 0 && rect.height === 0) continue;
        const label = (element.textContent ?? '').trim() || (element.getAttribute('aria-label') ?? '?');
        if (rect.left < outer.left - 0.5 || rect.right > outer.right + 0.5) problems.push(`${name}: «${label}» за межами блоку`);
        if (rect.left < -0.5 || rect.right > viewport + 0.5) problems.push(`${name}: «${label}» за межами вікна`);
        for (const node of [element, ...Array.from(element.querySelectorAll('*'))]) {
          const html = node as HTMLElement;
          if (getComputedStyle(html).overflowX === 'visible') continue;
          if (html.scrollWidth > html.clientWidth + 1) problems.push(`${name}: «${label}» обрізано (${String(html.scrollWidth)} > ${String(html.clientWidth)})`);
        }
      }
    }
    return problems;
  });
}

/**
 * ✎ fx-doc-header-overlap (людина 10.12, live b62, ~1730 px): рядок рішення («Your decision … Open issues»), легенда статусів,
 * згорнута «Document header», лічильник проблем, Discussion/History і смужка місяців — прямокутники НЕ перетинаються, а
 * «Open issues» не обрізано всередині рядка рішення. Повертає перелік проблем (порожній — усе на своїх місцях).
 */
async function headOverlaps(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const parts: [string, Element][] = [];
    const add = (name: string, selector: string, root: ParentNode = document): void => {
      Array.from(root.querySelectorAll(selector)).forEach((element, index) => parts.push([index === 0 ? name : `${name}#${String(index)}`, element]));
    };
    // ✎ doc-head-a2: ряд 1 (заголовок + смужка місяців) і ряд 2 (стан, інструменти, дії) — рядка рішення/фактів/легенди більше немає.
    add('title', '[data-testid="document-page-head"] h1');
    add('Document header toggle', '[data-testid="document-header-toggle"]');
    add('month strip', '[data-testid="document-month-strip"]');
    add('status', '[data-testid="document-status"]');
    add('tools', '[data-testid="document-head-tools"]');
    add('actions', '[data-testid="document-actions"]');
    const triggers = document.querySelector('[data-inspector-triggers]');
    if (triggers !== null) Array.from(triggers.querySelectorAll('button')).forEach((button, i) => parts.push([`inspector button ${String(i)} «${(button.textContent ?? '').trim().slice(0, 24)}»`, button]));

    const rects = parts
      .map(([name, element]) => ({ name, element, rect: element.getBoundingClientRect() }))
      .filter((entry) => entry.rect.width > 0 && entry.rect.height > 0);
    const problems: string[] = [];
    for (let i = 0; i < rects.length; i += 1) {
      for (let j = i + 1; j < rects.length; j += 1) {
        const a = rects[i];
        const b = rects[j];
        if (a === undefined || b === undefined) continue;
        // Вкладені (рядок дій у блоці тощо) не рахуються: перетином є лише взаємне накладання сусідів.
        if (a.element.contains(b.element) || b.element.contains(a.element)) continue;
        const dx = Math.min(a.rect.right, b.rect.right) - Math.max(a.rect.left, b.rect.left);
        const dy = Math.min(a.rect.bottom, b.rect.bottom) - Math.max(a.rect.top, b.rect.top);
        if (dx > 1 && dy > 1) problems.push(`«${a.name}» перетинає «${b.name}» (${dx.toFixed(0)}×${dy.toFixed(0)} px)`);
      }
    }
    // Кожна частина лишається всередині свого ряду (смужка й заголовок — ряд 1, стан/інструменти/дії — ряд 2).
    for (const [rowSelector, partSelectors] of [
      ['[data-testid="document-page-head"]', ['[data-testid="document-month-strip"]', '[data-testid="document-page-head"] h1']],
      ['[data-testid="document-toolbar"]', ['[data-testid="document-status"]', '[data-testid="document-head-tools"]', '[data-testid="document-actions"]']],
    ] as const) {
      const row = document.querySelector(rowSelector);
      if (row === null) continue;
      const r = row.getBoundingClientRect();
      for (const selector of partSelectors) {
        const part = document.querySelector(selector);
        if (part === null) continue;
        const p = part.getBoundingClientRect();
        if (p.width > 0 && (p.right > r.right + 1 || p.left < r.left - 1 || p.bottom > r.bottom + 1 || p.top < r.top - 1)) {
          problems.push(`${selector} виходить за свій ряд ${rowSelector}`);
        }
      }
    }
    // Праворуч від відкритого інспектора нічого не лишається: смужка місяців і кнопки — у видимій області (переносяться, не виходять).
    const aside = document.querySelector('aside.ecr-insp');
    // Від 1181 px інспектор СТИСКАЄ робочу область (inspector.css); нижче - шар поверх неї, тож межа - вікно.
    const limit = aside === null || document.documentElement.clientWidth <= 1180 ? document.documentElement.clientWidth : aside.getBoundingClientRect().left;
    for (const selector of ['[data-testid="document-month-strip"]', '[data-testid="document-head-tools"]', '[data-testid="document-status"]', '[data-testid="document-actions"]']) {
      const part = document.querySelector(selector);
      if (part === null) continue;
      const p = part.getBoundingClientRect();
      if (p.width > 0 && p.right > limit + 1) problems.push(`${selector} виходить за видиму область (${p.right.toFixed(0)} > ${limit.toFixed(0)})`);
    }
    // ✎ doc-head-a2: заголовок — один рядок із title (обрізання «…» дозволене, але не перенос на два рядки).
    const heading = document.querySelector<HTMLElement>('[data-testid="document-page-head"] h1');
    if (heading !== null && heading.getAttribute('title') === null) problems.push('заголовок без атрибута title');
    return problems;
  });
}

async function setLanguage(page: Page, language: string | null): Promise<void> {
  const response =
    language === null
      ? await page.request.delete('/api/v1/me/preferences/language')
      : await page.request.put('/api/v1/me/preferences/language', { data: JSON.stringify(language), headers: { 'Content-Type': 'application/json' } });
  expect([200, 204, 404], `мова профілю: ${String(response.status())}`).toContain(response.status());
}

/** Відкрити місячний документ на періоді й дочекатися дій. */
async function openMonthly(page: Page, documentId: number, periodKey: number): Promise<void> {
  await page.goto(`/documents/${String(documentId)}?periodKey=${String(periodKey)}`);
  await expect(page.getByTestId('document-actions'), 'рядка дій немає').toBeVisible({ timeout: 60_000 });
  await expect(page.getByTestId('document-actions-pending')).toHaveCount(0, { timeout: 60_000 });
  await expect(page.getByTestId('document-head-month')).toHaveAttribute('data-period-key', String(periodKey), { timeout: 30_000 });
  await page.waitForTimeout(1_500);
}

async function shots(page: Page, name: string): Promise<void> {
  mkdirSync(ShotsDir, { recursive: true });
  const html = page.locator('html');
  const original = await html.getAttribute('data-mantine-color-scheme');
  for (const scheme of ['light', 'dark'] as const) {
    await page.evaluate((value) => document.documentElement.setAttribute('data-mantine-color-scheme', value), scheme);
    await page.waitForTimeout(300);
    await page.screenshot({ path: path.join(ShotsDir, `${name}-${scheme}.png`) });
  }
  await page.evaluate((value) => document.documentElement.setAttribute('data-mantine-color-scheme', value ?? 'light'), original);
}

/** Відкрити документ і дочекатися сітки та дій (скелет дій зник). */
async function openDocument(page: Page, arranged: Arranged): Promise<void> {
  await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.anchor)}`);
  await expect(page.locator('revo-grid').first(), 'сітка не з’явилась').toBeVisible({ timeout: 90_000 });
  await expect(page.getByTestId('document-actions'), 'рядка дій немає').toBeVisible({ timeout: 60_000 });
  await expect(page.getByTestId('document-actions-pending')).toHaveCount(0, { timeout: 60_000 });
  await page.waitForTimeout(1_500);
}

let arranged: Arranged;

test.beforeAll(async ({ browser }) => {
  test.setTimeout(180_000);
  const admin = await signedIn(browser, Admin.userName, Admin.password);
  try {
    arranged = await arrange(browser, admin.request);
  } finally {
    await admin.close();
  }
});

for (const role of ['approver', 'owner'] as const) {
  test(`docHeadGeometry: ${role} — 12 months at 1366 and 1600: actions block, row 2 and grid top move ≤ 1 px (AC-0)`, async ({ browser }) => {
    const context =
      role === 'approver' ? await signedIn(browser, Admin.userName, Admin.password) : await signedIn(browser, arranged.ownerUserName, OwnerPassword);
    try {
      const page = await context.newPage();
      for (const size of Widths) {
        await page.setViewportSize(size);
        await openDocument(page, arranged);

        // AC-4: висота шапки до першого перемикання — у вивід (порівняння до/після змін).
        const toolbarTop = (await boxOf(page, 'document-toolbar')).y;
        const top = await gridTop(page);
        console.log(`[docHead] ${role} ${String(size.width)}: toolbar top ${toolbarTop.toFixed(1)}, grid top ${top.toFixed(1)}, header ${(top - toolbarTop).toFixed(1)} px`);
        await shots(page, `${role}-${String(size.width)}`);

        // ⛔ Рядок, що падає ДО зміни: смужки місяців не було (меню «Month: …»).
        const strip = page.getByTestId('document-month-strip');
        await expect(strip, 'смужка місяців').toBeVisible({ timeout: 30_000 });

        const samples: { month: number; actions: Box; row2: Box; grid: number; rows: number; buttons: string }[] = [];
        for (let m = 1; m <= 12; m += 1) {
          const key = String(arranged.year * 100 + m);
          const button = strip.locator(`[data-action-month="${key}"]`);
          await button.click();
          await expect(button).toHaveAttribute('aria-pressed', 'true');
          await expect(page.getByTestId('document-head-month')).toHaveAttribute('data-period-key', key);
          await expect(page.getByTestId('document-actions-pending')).toHaveCount(0, { timeout: 30_000 });
          await page.waitForTimeout(400);
          // ✎ doc-head-a2: кнопки інспектора — в інструментах ряду 2; жодна дія не обрізана (кожна кнопка, рев'ю #1083).
          await expect(page.locator('[data-testid="document-head-tools"] [data-inspector-triggers]')).toBeVisible();
          expect(await clippedActions(page), `${role} ${String(size.width)} місяць ${key}`).toEqual([]);
          // ✎ ux-head-waiting-in-strip: окремого рядка «Waiting for you» немає; «Next waiting ›» — одна й лише в смузі.
          await expect(page.getByTestId('document-head-waiting')).toHaveCount(0);
          expect(await page.getByTestId('document-head-next-waiting').count()).toBeLessThanOrEqual(1);
          expect(await page.locator('[data-testid="document-month-strip"] [data-testid="document-head-next-waiting"]').count()).toBe(await page.getByTestId('document-head-next-waiting').count());
          samples.push({
            month: m,
            actions: await boxOf(page, 'document-actions'),
            row2: await boxOf(page, 'document-toolbar'),
            grid: await gridTop(page),
            // ✎ doc-head-a2 (A″): рядки під станом (підсумок, CHECK/PROBLEM, повернення) з'являються лише
            // з причиною і свідомо зсувають сітку; решта шапки — ні. Тому стабільність сітки міряємо без їхньої висоти.
            rows: await page.evaluate(() => document.querySelector('[data-testid="document-head-rows"]')?.getBoundingClientRect().height ?? 0),
            buttons: (await page.getByTestId('document-actions').locator('button, a').allInnerTexts()).join(' · '),
          });
        }
        for (const s of samples) {
          console.log(
            `[docHead] ${role} ${String(size.width)} m${String(s.month)}: actions ${s.actions.x.toFixed(1)},${s.actions.y.toFixed(1)} ${s.actions.width.toFixed(1)}×${s.actions.height.toFixed(1)}; row2 y ${s.row2.y.toFixed(1)} h ${s.row2.height.toFixed(1)}; grid ${s.grid.toFixed(1)} rows ${s.rows.toFixed(1)}; [${s.buttons}]`,
          );
        }

        const where = `${role} @ ${String(size.width)}`;
        expect(spread(samples.map((s) => s.actions.x)), `${where}: блок дій зсувається по x`).toBeLessThanOrEqual(1);
        expect(spread(samples.map((s) => s.actions.y)), `${where}: блок дій зсувається по y`).toBeLessThanOrEqual(1);
        expect(spread(samples.map((s) => s.actions.width)), `${where}: ширина блоку дій змінюється`).toBeLessThanOrEqual(1);
        expect(spread(samples.map((s) => s.actions.height)), `${where}: висота блоку дій змінюється`).toBeLessThanOrEqual(1);
        expect(spread(samples.map((s) => s.row2.y)), `${where}: ряд 2 шапки зсувається`).toBeLessThanOrEqual(1);
        expect(spread(samples.map((s) => s.row2.height)), `${where}: висота ряду 2 шапки змінюється`).toBeLessThanOrEqual(1);
        expect(spread(samples.map((s) => s.grid - s.rows)), `${where}: верх сітки зсувається (без рядків-причин)`).toBeLessThanOrEqual(1);
        // Сторінка без горизонтальної прокрутки (UX-чекліст, 1366 і 1600).
        expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth), `${where}: горизонтальна прокрутка`).toBeLessThanOrEqual(0);

        // Випадок людини (AC-0): Jan → Feb → Dec — кнопки міняються лише всередині блоку.
        for (const m of [1, 2, 12]) {
          await strip.locator(`[data-action-month="${String(arranged.year * 100 + m)}"]`).click();
          await page.waitForTimeout(400);
          await shots(page, `${role}-${String(size.width)}-m${String(m).padStart(2, '0')}`);
        }
      }
    } finally {
      await context.close();
    }
  });
}

for (const role of ['approver', 'owner'] as const) {
  test(`docHeadGeometry: ${role} — header parts do not overlap at 1366, 1600, 1730 and at 125%/150% zoom (1280, 1093, 1067, 911 CSS px), inspector closed and open (fx-doc-header-overlap)`, async ({ browser }) => {
    const context =
      role === 'approver' ? await signedIn(browser, Admin.userName, Admin.password) : await signedIn(browser, arranged.ownerUserName, OwnerPassword);
    try {
      const page = await context.newPage();
      // Розмір тексту (налаштування «Text size»: звичайний / extra large) - людина 10.12: «текст більший» - теж без накладання.
      for (const textSize of ['normal', 'xlarge'] as const) {
        for (const width of [1366, 1600, 1730, 1280, 1093, 1067, 911]) {
          await page.setViewportSize({ width, height: 900 });
          await openDocument(page, arranged);
          const aside = page.locator('aside.ecr-insp');
          const issues = page.locator('[data-inspector-issues]');
          // Інспектор міг лишитись відкритим з попереднього проходу - закриваємо (клік DOM-ом: вузьке вікно).
          if ((await aside.count()) > 0) await issues.evaluate((element) => (element as HTMLElement).click());
          await expect(aside).toHaveCount(0, { timeout: 15_000 });
          if (textSize === 'xlarge') await page.evaluate(() => document.documentElement.setAttribute('data-ecr-text-size', 'xlarge'));
          const where = `${role} ${String(width)} текст ${textSize}`;
          for (const month of [2, 3]) {
            await page.getByTestId('document-month-strip').locator(`[data-action-month="${String(arranged.year * 100 + month)}"]`).click();
            await page.waitForTimeout(400);
            expect.soft(await headOverlaps(page), `${where}, місяць ${String(month)}, інспектор закрито`).toEqual([]);
          }
          await shots(page, `overlap-${role}-${String(width)}-${textSize}-closed`);
          await issues.evaluate((element) => (element as HTMLElement).click());
          await expect(aside).toBeVisible({ timeout: 15_000 });
          await page.waitForTimeout(600);
          expect.soft(await headOverlaps(page), `${where}, відкрито Issues`).toEqual([]);
          await shots(page, `overlap-${role}-${String(width)}-${textSize}-issues`);
        }
      }
    } finally {
      await context.close();
    }
  });
}

/**
 * ✎ fx-ux-b48-meds AC-6 + ✎ doc-head-a2 (тестер b48, live b74: розмір тексту A++, 1366 px — підказки подання лягали на «Last
 * calculation» і «Changes»). У макеті A″ підказок подання й ряду фактів немає: ряд 2 (стан, інструменти, дії) — один блок, а
 * умовні рядки (`document-head-rows`) стоять під ним. Тут за A++ кожна частина шапки лишається в своєму місці: ряди умовних
 * повідомлень не перетинають ряд 2, жодна частина не обрізана й не виходить за вікно.
 */
async function hintBandProblems(page: Page): Promise<{ problems: string[]; hints: number }> {
  return page.evaluate(() => {
    const rect = (element: Element): DOMRect => element.getBoundingClientRect();
    const problems: string[] = [];
    const row2 = document.querySelector('[data-testid="document-toolbar"]');
    const rows = Array.from(document.querySelectorAll('[data-testid="document-head-rows"] > *')).filter((element) => rect(element).width > 0);
    for (const row of rows) {
      const label = `«${(row.textContent ?? '').trim().slice(0, 28)}»`;
      const r = rect(row);
      if (row2 !== null) {
        const o = rect(row2);
        const dx = Math.min(r.right, o.right) - Math.max(r.left, o.left);
        const dy = Math.min(r.bottom, o.bottom) - Math.max(r.top, o.top);
        if (dx > 1 && dy > 1) problems.push(`рядок ${label} перетинає ряд 2 (${dx.toFixed(0)}x${dy.toFixed(0)} px)`);
        if (r.top < o.bottom - 0.5) problems.push(`рядок ${label} вище низу ряду 2 (${r.top.toFixed(1)} < ${o.bottom.toFixed(1)})`);
      }
      if (r.left < -0.5 || r.right > document.documentElement.clientWidth + 0.5) problems.push(`рядок ${label} поза вікном`);
      if ((row as HTMLElement).scrollWidth > (row as HTMLElement).clientWidth + 1) problems.push(`рядок ${label} обрізаний`);
    }
    // Кожен чип стану й кожна кнопка дій — не обрізані (A++ не ховає текст під краєм).
    for (const selector of ['[data-testid="document-status"] > *', '[data-testid="document-actions"] button']) {
      Array.from(document.querySelectorAll<HTMLElement>(selector))
        .filter((element) => rect(element).width > 0)
        .forEach((element) => {
          if (element.scrollWidth > element.clientWidth + 1) problems.push(`${selector} «${(element.textContent ?? '').trim().slice(0, 28)}» обрізано (${String(element.scrollWidth)} > ${String(element.clientWidth)})`);
        });
    }

    return { problems, hints: rows.length };
  });
}

for (const role of ['approver', 'owner'] as const) {
  test(`docHeadGeometry: ${role} at text size A++ and 1366 — conditional rows sit under row 2, nothing overlaps or is clipped (fx-ux-b48-meds AC-6, doc-head-a2)`, async ({ browser }) => {
    const context =
      role === 'approver' ? await signedIn(browser, Admin.userName, Admin.password) : await signedIn(browser, arranged.ownerUserName, OwnerPassword);
    try {
      const page = await context.newPage();
      await page.setViewportSize({ width: 1366, height: 900 });
      for (const month of [3, 4, 6, 9, 12]) {
        const key = arranged.year * 100 + month;
        await openMonthly(page, arranged.monthlyDocumentId, key);
        await page.evaluate(() => document.documentElement.setAttribute('data-ecr-text-size', 'xlarge'));
        await page.waitForTimeout(600);
        const { problems } = await hintBandProblems(page);
        expect.soft(problems, `${role} A++ 1366, місяць ${String(key)}`).toEqual([]);
        expect.soft(await headOverlaps(page), `${role} A++ 1366, місяць ${String(key)}: частини шапки`).toEqual([]);
        if (month === 12) await shots(page, `a-plus-plus-${role}-1366`);
      }
    } finally {
      await context.close();
    }
  });
}

/**
 * ✎ fx-dochead-b63 + ✎ doc-head-a2 (людина 11.12, live b63 ~1885 px, doc 96, погоджувач на поданому місяці: «знов помилка»): ряд 2
 * (`document-toolbar`: стан · інструменти · дії) — один блок; «Document header» — окремий ряд під ним (`document-head-header-row`),
 * від лівого краю. Тут на 1366, 1600 і 1885: стан, кнопки інспектора й дії не перетинаються й лежать усередині ряду 2; на ≥ 1366
 * вони в одному рядку; від низу шапки до верху картки сітки ≤ 16 px.
 */
async function decisionRowProblems(page: Page, wide: boolean): Promise<{ problems: string[]; gap: number }> {
  return page.evaluate((isWide) => {
    const problems: string[] = [];
    const box = (selector: string): DOMRect | null => {
      const element = document.querySelector(selector);
      if (element === null) return null;
      const rect = element.getBoundingClientRect();

      return rect.width > 0 && rect.height > 0 ? rect : null;
    };
    const row2 = box('[data-testid="document-toolbar"]');
    if (row2 === null) return { problems: ['ряду 2 шапки немає'], gap: Number.NaN };
    const parts: [string, DOMRect | null][] = [
      ['status', box('[data-testid="document-status"]')],
      ['inspector buttons', box('[data-testid="document-head-tools"] [data-inspector-triggers]')],
      ['actions', box('[data-testid="document-actions"]')],
      ['Document header toggle', box('[data-testid="document-header-toggle"]')],
    ];
    if (parts[1]?.[1] === null) problems.push('кнопок інспектора немає в ряду 2');
    if (parts[3]?.[1] === null) problems.push('згорнутої «Document header» немає');
    // «Document header» — ОКРЕМИЙ ряд під рядом 2, від лівого краю.
    const headerToggle = parts[3]?.[1] ?? null;
    if (headerToggle !== null) {
      if (headerToggle.top < row2.bottom - 1) problems.push('«Document header» не під рядом 2');
      if (Math.abs(headerToggle.left - row2.left) > 4) problems.push(`«Document header» не від лівого краю (${headerToggle.left.toFixed(0)} проти ${row2.left.toFixed(0)})`);
    }
    if (document.documentElement.scrollWidth > document.documentElement.clientWidth + 1) problems.push('горизонтальний скрол сторінки');
    const shown = parts.filter((entry): entry is [string, DOMRect] => entry[1] !== null);
    for (let i = 0; i < shown.length; i += 1) {
      for (let j = i + 1; j < shown.length; j += 1) {
        const [an, a] = shown[i] as [string, DOMRect];
        const [bn, b] = shown[j] as [string, DOMRect];
        const dx = Math.min(a.right, b.right) - Math.max(a.left, b.left);
        const dy = Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top);
        if (dx > 0.5 && dy > 0.5) problems.push(`«${an}» перетинає «${bn}» (${dx.toFixed(0)}×${dy.toFixed(0)} px)`);
      }
    }
    // Частини ряду 2 — усередині нього; на ширині ≥ 1366 — в одному рядку (середина кожної у висоті ряду 2).
    for (const [name, rect] of shown) {
      if (name === 'Document header toggle') continue;
      if (rect.left < row2.left - 1 || rect.right > row2.right + 1) problems.push(`«${name}» виходить за ряд 2 по горизонталі`);
      const middle = (rect.top + rect.bottom) / 2;
      if (isWide && (middle < row2.top - 1 || middle > row2.bottom + 1)) {
        problems.push(`«${name}» не в ряду 2 (середина ${middle.toFixed(0)}, ряд ${row2.top.toFixed(0)}–${row2.bottom.toFixed(0)})`);
      }
    }
    // Від 1600: слово «Document header» видно цілком (не «▸ Doc» / «Document head…» - e2e 48782647920, 48787997937). Ширина
    // тексту - за Range (дробова; scrollWidth цілий і пропускав нестачу < 1 px, яку вже видно трикрапкою).
    const title = document.querySelector<HTMLElement>('[data-testid="document-header-toggle"] > span:nth-child(2)');
    if (title !== null) {
      const range = document.createRange();
      range.selectNodeContents(title);
      const text = range.getBoundingClientRect().width;
      const visible = title.getBoundingClientRect().width;
      if (visible === 0 || text > visible + 0.25 || title.scrollWidth > title.clientWidth) {
        problems.push(`«Document header» обрізано (текст ${text.toFixed(1)} > ${visible.toFixed(1)} px)`);
      }
    }
    const head = box('[data-testid="document-head"]');
    const headerRow = box('[data-testid="document-head-header-row"]');
    const card = box('.ecr-doc-split');
    const headBottom = Math.max(head?.bottom ?? Number.NaN, headerRow?.bottom ?? Number.NaN);
    const gap = card === null || Number.isNaN(headBottom) ? Number.NaN : card.top - headBottom;

    return { problems, gap };
  }, wide);
}

test('docHeadGeometry: approver on a Submitted month — row 2 (status, inspector buttons, Approve/Reject) without overlap, Document header on its own row below, grid ≤ 16 px under the header at 1366, 1600, 1885 (fx-dochead-b63, doc-head-a2)', async ({ browser }) => {
  const context = await signedIn(browser, Admin.userName, Admin.password);
  try {
    const page = await context.newPage();
    for (const width of [1024, 1366, 1600, 1885]) {
      await page.setViewportSize({ width, height: 900 });
      await openDocument(page, arranged);
      await page.getByTestId('document-month-strip').locator(`[data-action-month="${String(arranged.year * 100 + 2)}"]`).click();
      // ✎ doc-head-a2: рішення — кнопки Approve + Reject (а не data-next-kind).
      await expect(page.getByTestId('document-approve')).toBeVisible({ timeout: 30_000 });
      await expect(page.getByTestId('document-reject')).toBeVisible();
      await expect(page.getByTestId('document-header-toggle')).toBeVisible();
      await page.waitForTimeout(600);
      const { problems, gap } = await decisionRowProblems(page, width >= 1366);
      console.log(`[docHead] b63 approver ${String(width)}: header→grid ${gap.toFixed(1)} px; ${problems.join('; ') || 'ok'}`);
      // Легенди-popup більше немає взагалі: ні після кліку, ні поки вказівник над місяцем.
      await expect(page.getByTestId('document-month-legend-popup')).toHaveCount(0);
      await page.mouse.move(5, 5);
      await expect(page.getByTestId('document-month-legend-popup')).toHaveCount(0);
      await shots(page, `band-approver-${String(width)}`);
      expect.soft(problems, `${String(width)} px`).toEqual([]);
      expect.soft(gap, `${String(width)} px: від низу шапки до картки сітки`).toBeLessThanOrEqual(16);
      expect.soft(gap, `${String(width)} px: картка сітки під шапкою, а не на ній`).toBeGreaterThanOrEqual(0);
    }
  } finally {
    await context.close();
  }
});

/**
 * ✎ fx-grid-toolbar-gap (людина 11.12: «порожні смуги в документі»): у картці сітки між рядком кнопок (Undo … Lock rows…) і
 * підказкою «Select a cell to see what is in it» було ~60-120 px порожнього місця (резерв двох рядків панелі + порожній рядок
 * стану між ними). Тут на 1366, 1600 і 1885: від низу найнижчої кнопки панелі до верху підказки ≤ 12 px.
 */
test('docHeadGeometry: grid card — toolbar buttons → "Select a cell…" hint ≤ 12 px at 1366, 1600, 1885 (fx-grid-toolbar-gap)', async ({ browser }) => {
  const context = await signedIn(browser, Admin.userName, Admin.password);
  try {
    const page = await context.newPage();
    for (const width of [1366, 1600, 1885]) {
      await page.setViewportSize({ width, height: 900 });
      await openDocument(page, arranged);
      await expect(page.locator('[data-grid-toolbar] button').first()).toBeVisible({ timeout: 30_000 });
      await expect(page.locator('[data-formula-bar]').first()).toBeVisible({ timeout: 30_000 });
      await page.waitForTimeout(600);
      const gap = await page.evaluate(() => {
        const toolbar = document.querySelector('[data-table-selected="true"] [data-grid-toolbar]') ?? document.querySelector('[data-grid-toolbar]');
        const hint = (toolbar?.closest('.ecr-doc-work') ?? document).querySelector('[data-formula-bar]');
        if (toolbar === null || hint === null) return Number.NaN;
        const bottoms = Array.from(toolbar.querySelectorAll<HTMLElement>('button, select'))
          .map((element) => element.getBoundingClientRect())
          .filter((rect) => rect.width > 0 && rect.height > 0)
          .map((rect) => rect.bottom);

        return hint.getBoundingClientRect().top - Math.max(...bottoms);
      });
      console.log(`[docHead] grid-toolbar-gap ${String(width)}: buttons→hint ${gap.toFixed(1)} px`);
      await shots(page, `grid-toolbar-gap-${String(width)}`);
      expect.soft(gap, `${String(width)} px: від низу кнопок панелі до підказки`).toBeLessThanOrEqual(12);
      expect.soft(gap, `${String(width)} px: підказка під панеллю`).toBeGreaterThanOrEqual(0);
    }
  } finally {
    await context.close();
  }
});

/**
 * ✎ fx-live-b64-meds AC-3 (тестер b64): ~40 px порожньо між підказкою «Select a cell…» і заголовками колонок, 18 px від шапки
 * документа до картки аркуша. Тут на 1366, 1600, 1885: підказка → сітка ≤ 12 px, шапка → картка ≤ 12 px.
 */
test('docHeadGeometry: hint → grid ≤ 12 px and document header → sheet card ≤ 12 px at 1366, 1600, 1885 (fx-live-b64-meds AC-3)', async ({ browser }) => {
  const context = await signedIn(browser, Admin.userName, Admin.password);
  try {
    const page = await context.newPage();
    for (const width of [1366, 1600, 1885]) {
      await page.setViewportSize({ width, height: 900 });
      await openDocument(page, arranged);
      await expect(page.locator('[data-formula-bar]').first()).toBeVisible({ timeout: 30_000 });
      await expect(page.locator('revo-grid').first()).toBeVisible({ timeout: 30_000 });
      await page.waitForTimeout(600);
      const gaps = await page.evaluate(() => {
        const hint = document.querySelector('[data-formula-bar]');
        const grid = hint?.closest('.ecr-doc-work')?.querySelector('revo-grid') ?? document.querySelector('revo-grid');
        const head = document.querySelector('[data-testid="document-head"]');
        const card = document.querySelector('.ecr-doc-split');
        const gap = (above: Element | null | undefined, below: Element | null | undefined): number =>
          above == null || below == null ? Number.NaN : below.getBoundingClientRect().top - above.getBoundingClientRect().bottom;

        // Між підказкою й сіткою може стояти рядок «no rows yet · Add row» (порожня динамічна таблиця) - це зміст, а не порожнеча:
        // міряємо проміжки «підказка → перший елемент» і «останній елемент → сітка».
        const row = hint?.parentElement ?? null;
        const between: Element[] = [];
        for (let node = row?.nextElementSibling ?? null; node !== null && !node.contains(grid ?? null); node = node.nextElementSibling) between.push(node);

        return {
          hintToGrid: Math.max(gap(row, between[0] ?? grid), gap(between[between.length - 1] ?? row, grid)),
          headToCard: gap(head, card),
        };
      });
      console.log(`[docHead] b64 AC-3 ${String(width)}: hint→grid ${gaps.hintToGrid.toFixed(1)} px; header→card ${gaps.headToCard.toFixed(1)} px`);
      await shots(page, `hint-grid-gap-${String(width)}`);
      expect.soft(gaps.hintToGrid, `${String(width)} px: від підказки до сітки`).toBeLessThanOrEqual(12);
      expect.soft(gaps.hintToGrid, `${String(width)} px: сітка під підказкою`).toBeGreaterThanOrEqual(0);
      expect.soft(gaps.headToCard, `${String(width)} px: від шапки до картки`).toBeLessThanOrEqual(12);
      expect.soft(gaps.headToCard, `${String(width)} px: картка під шапкою`).toBeGreaterThanOrEqual(0);
    }
  } finally {
    await context.close();
  }
});

test('docHeadGeometry: approver — the approve / return / reopen actions work from the new header (AC-2)', async ({ browser }) => {
  const context = await signedIn(browser, Admin.userName, Admin.password);
  try {
    const page = await context.newPage();
    await page.setViewportSize({ width: 1366, height: 768 });
    await openDocument(page, arranged);
    const strip = page.getByTestId('document-month-strip');
    const month = (m: number): string => String(arranged.year * 100 + m);

    // Лютий поданий: «Your decision», Approve + «Return for edits».
    await strip.locator(`[data-action-month="${month(2)}"]`).click();
    // ✎ doc-head-a2: рішення погоджувача — кнопки Approve + Reject (data-next-kind немає).
    await expect(page.getByTestId('document-approve')).toBeVisible();
    await expect(page.getByTestId('document-reject')).toBeVisible();
    await expect(page.getByTestId('document-reject')).toHaveText('Return for edits');
    await page.getByTestId('document-approve').click();
    const approveDialog = page.getByRole('dialog');
    await approveDialog.getByRole('button', { name: /^Approve$/ }).click();
    await expect(strip.locator(`[data-action-month="${month(2)}"]`)).toHaveAttribute('data-month-status', 'Approved', { timeout: 30_000 });

    // Затверджений лютий: «Reopen for edits» з причиною → чернетка.
    await expect(page.getByTestId('document-reopen')).toHaveText('Reopen for edits', { timeout: 30_000 });
    await page.getByTestId('document-reopen').click();
    const reopenDialog = page.getByRole('dialog');
    await reopenDialog.getByRole('textbox').fill('e2e: повернути лютий');
    await reopenDialog.getByRole('button', { name: /^Reopen for edits$/ }).click();
    await expect(strip.locator(`[data-action-month="${month(2)}"]`)).toHaveAttribute('data-month-status', 'Draft', { timeout: 30_000 });
  } finally {
    await context.close();
  }
});

test('docHeadGeometry: owner — submit from the new header; Submitted month waits for the approver (AC-2)', async ({ browser }) => {
  const context = await signedIn(browser, arranged.ownerUserName, OwnerPassword);
  try {
    const page = await context.newPage();
    await page.setViewportSize({ width: 1366, height: 768 });
    await openDocument(page, arranged);
    const strip = page.getByTestId('document-month-strip');
    const april = String(arranged.year * 100 + 4);

    await strip.locator(`[data-action-month="${april}"]`).click();
    // ✎ doc-head-a2: власник на чернетці — кнопка подання (data-next-kind немає).
    await expect(page.getByTestId('document-submit')).toBeVisible();
    const submit = page.getByTestId('document-submit');
    await expect(submit).toHaveAttribute('data-period-key', april, { timeout: 30_000 });
    await submit.click();
    await page.getByRole('dialog').getByRole('button', { name: /^Submit$/ }).click();
    await expect(strip.locator(`[data-action-month="${april}"]`)).toHaveAttribute('data-month-status', 'Submitted', { timeout: 30_000 });
    await expect(page.getByTestId('document-head-role')).toHaveAttribute('data-role-line', 'viewSubmitted', { timeout: 30_000 });
    await expect(page.getByTestId('document-submit')).toHaveCount(0);
    await expect(page.getByTestId('document-approve')).toHaveCount(0);
  } finally {
    await context.close();
  }
});

test('docHeadGeometry: monthly document — month and status in the header, no month strip (AC-5)', async ({ browser }) => {
  const documentId = process.env['ECR_E2E_DOCUMENT'] ?? '';
  const periodKey = process.env['ECR_E2E_PERIOD'] ?? '';
  expect(documentId, 'ECR_E2E_DOCUMENT (стенд)').not.toBe('');
  const context = await signedIn(browser, Admin.userName, Admin.password);
  try {
    const page = await context.newPage();
    for (const size of Widths) {
      await page.setViewportSize(size);
      await page.goto(`/documents/${documentId}?periodKey=${periodKey}`);
      await expect(page.getByTestId('document-actions-pending')).toHaveCount(0, { timeout: 60_000 });
      await expect(page.getByTestId('document-head-month')).toHaveAttribute('data-period-key', periodKey, { timeout: 30_000 });
      await expect(page.getByTestId('document-month-strip')).toHaveCount(0);
      await expect(page.getByTestId('document-toolbar')).toBeVisible();
      await page.waitForTimeout(1_000);
      expect(await clippedActions(page), `місячний стенда ${String(size.width)}`).toEqual([]);
      await shots(page, `monthly-${String(size.width)}`);
    }
  } finally {
    await context.close();
  }
});

test('docHeadGeometry: approver on a monthly Submitted sheet and owner on Draft — no action is clipped (review #1083)', async ({ browser }) => {
  const longest = arranged.year * 100 + LongestMonth.en;
  const march = arranged.year * 100 + 3;
  const approver = await signedIn(browser, Admin.userName, Admin.password);
  try {
    const page = await approver.newPage();
    for (const size of Widths) {
      await page.setViewportSize(size);
      await openMonthly(page, arranged.monthlyDocumentId, longest);
      await expect(page.getByTestId('document-approve'), 'погоджувач без «Approve»').toHaveText(`Approve: September ${String(arranged.year)}`);
      await expect(page.getByTestId('document-reject'), 'погоджувач без «Return for edits»').toHaveText(`Return for edits: September ${String(arranged.year)}`);
      expect(await clippedActions(page), `погоджувач, місячний Submitted, ${String(size.width)}`).toEqual([]);
      await shots(page, `approver-monthly-submitted-${String(size.width)}`);
    }
  } finally {
    await approver.close();
  }

  const owner = await signedIn(browser, arranged.ownerUserName, OwnerPassword);
  try {
    const page = await owner.newPage();
    for (const size of Widths) {
      await page.setViewportSize(size);
      await openMonthly(page, arranged.monthlyDocumentId, march);
      await expect(page.getByTestId('document-submit'), 'власник без «Submit»').toBeVisible();
      expect(await clippedActions(page), `власник, місячний Draft, ${String(size.width)}`).toEqual([]);
      await shots(page, `owner-monthly-draft-${String(size.width)}`);
    }
  } finally {
    await owner.close();
  }
});

/**
 * ✎ ux-header-clip-1366-inspector (AC-U): рік і місяць, поданий місяць (погоджувач: Return for edits · More · Approve) і чернетка
 * (власник: Validate · More · Submit), меню розгорнуте, Issues відкрито, 1366 і 1600 — жодна дія, вкладка місяця чи мітка
 * періоду не під інспектором.
 */
test('docHeadGeometry: menu expanded and Issues open at 1366 and 1600 — no header action, month tab or period badge under the inspector, year and month, Submitted and Draft (ux-header-clip-1366-inspector)', async ({ browser }) => {
  const cases = [
    // Рік: лютий повернуто тестом AC-2 у чернетку, квітень подав власник (AC-2) — поданий місяць року тут квітень.
    { who: 'approver', documentId: arranged.documentId, month: 4 },
    { who: 'approver', documentId: arranged.monthlyDocumentId, month: LongestMonth.en },
    { who: 'owner', documentId: arranged.documentId, month: 5 },
    { who: 'owner', documentId: arranged.monthlyDocumentId, month: 5 },
  ] as const;
  for (const role of ['approver', 'owner'] as const) {
    const context =
      role === 'approver' ? await signedIn(browser, Admin.userName, Admin.password) : await signedIn(browser, arranged.ownerUserName, OwnerPassword);
    try {
      const page = await context.newPage();
      for (const c of cases.filter((x) => x.who === role)) {
        // ✎ ux-tester-b48-meds AC-6 (координатор 15.12: та сама шапка, одне рішення): і за розміру тексту A++ — нічого не під
        // інспектором, підказки подання не лягають на ряд фактів.
        for (const [width, textSize] of [[1366, 'normal'], [1600, 'normal'], [1366, 'xlarge']] as const) {
          await page.setViewportSize({ width, height: 900 });
          const key = arranged.year * 100 + c.month;
          if (c.documentId === arranged.documentId) {
            // Річний документ відкривається на місяці, що потребує уваги; потрібний місяць — вкладкою смуги (як у тестах вище).
            await openDocument(page, arranged);
            await page.getByTestId('document-month-strip').locator(`[data-action-month="${String(key)}"]`).click();
            await expect(page.getByTestId('document-actions-pending')).toHaveCount(0, { timeout: 30_000 });
            await expect(page.getByTestId('document-head-month')).toHaveAttribute('data-period-key', String(key), { timeout: 30_000 });
            await page.waitForTimeout(1_500);
          } else {
            await openMonthly(page, c.documentId, key);
          }
          const expand = page.getByRole('button', { name: /^Expand menu/ });
          if (await expand.isVisible()) await expand.click();
          const aside = page.locator('aside.ecr-insp');
          if ((await aside.count()) === 0) await page.locator('[data-inspector-issues]').evaluate((element) => (element as HTMLElement).click());
          await expect(aside).toBeVisible({ timeout: 15_000 });
          if (textSize === 'xlarge') await page.evaluate(() => document.documentElement.setAttribute('data-ecr-text-size', 'xlarge'));
          await page.waitForTimeout(600);
          const kind = c.documentId === arranged.documentId ? 'year' : 'month';
          const where = `${role} ${kind} місяць ${String(c.month)} ${String(width)} px ${textSize}`;
          expect(await headClipped(page), where).toEqual([]);
          if (textSize === 'xlarge') expect.soft((await hintBandProblems(page)).problems, `${where}: підказки подання`).toEqual([]);
          await shots(page, `clip-${role}-${kind}-${String(width)}-${textSize}`);
        }
      }
    } finally {
      await context.close();
    }
  }
});

for (const language of ['ru', 'kz'] as const) {
  test(`docHeadGeometry: ${language} at 1366 — yearly and monthly approver, nothing clipped (review #1083)`, async ({ browser }) => {
    const context = await signedIn(browser, Admin.userName, Admin.password);
    const page = await context.newPage();
    await setLanguage(page, language);
    try {
      await page.setViewportSize({ width: 1366, height: 768 });
      await openDocument(page, arranged);
      const strip = page.getByTestId('document-month-strip');
      for (const m of [1, 2, 3, 4]) {
        await strip.locator(`[data-action-month="${String(arranged.year * 100 + m)}"]`).click();
        await expect(page.getByTestId('document-actions-pending')).toHaveCount(0, { timeout: 30_000 });
        await page.waitForTimeout(400);
        expect(await clippedActions(page), `${language} рік, місяць ${String(m)}`).toEqual([]);
      }
      await shots(page, `approver-year-${language}-1366`);
      await openMonthly(page, arranged.monthlyDocumentId, arranged.year * 100 + LongestMonth[language]);
      await expect(page.getByTestId('document-approve')).toContainText({ ru: 'Сентябрь', kz: 'Желтоқсан' }[language]);
      await expect(page.getByTestId('document-reject')).toContainText({ ru: 'Сентябрь', kz: 'Желтоқсан' }[language]);
      expect(await clippedActions(page), `${language} місячний Submitted`).toEqual([]);
      await shots(page, `approver-monthly-submitted-${language}-1366`);
    } finally {
      await setLanguage(page, null);
      await context.close();
    }
  });
}


test('docHeadGeometry: no month legend or popup; each month button title equals its aria-label and names the state, inside the viewport at 1024, 1366, 1600, 1885 (doc-head-a2)', async ({ browser }) => {
  const context = await signedIn(browser, Admin.userName, Admin.password);
  try {
    const page = await context.newPage();
    for (const width of [1024, 1366, 1600, 1885]) {
      await page.setViewportSize({ width, height: 900 });
      await openDocument(page, arranged);
      const strip = page.getByTestId('document-month-strip');
      // ✎ doc-head-a2: ні постійної легенди, ні popup — стан місяця лише в title/aria-label кнопки.
      await expect(page.getByTestId('document-month-legend')).toHaveCount(0);
      await expect(page.getByTestId('document-month-legend-popup')).toHaveCount(0);
      const buttons = strip.locator('[data-action-month]');
      await expect(buttons).toHaveCount(12);
      for (let i = 0; i < 12; i += 1) {
        const button = buttons.nth(i);
        const title = await button.getAttribute('title');
        const label = await button.getAttribute('aria-label');
        expect(title, `${String(width)} px, місяць ${String(i + 1)}: title`).not.toBeNull();
        expect(title, `${String(width)} px, місяць ${String(i + 1)}: title = aria-label`).toBe(label);
        // «May 2026 — <state>»: після тире стоїть слово стану.
        expect(title, `${String(width)} px, місяць ${String(i + 1)}: title без слова стану`).toMatch(/ — \S+/);
        const box = await button.boundingBox();
        expect(box !== null && box.x >= 0 && box.x + box.width <= width, `місяць ${String(i + 1)} у вікні ${String(width)}`).toBe(true);
      }
      await buttons.last().hover();
      await page.keyboard.press('Escape');
      await page.mouse.move(5, 5);
      await buttons.first().focus();
      await expect(page.getByRole('tooltip')).toHaveCount(0);
      await expect(page.getByTestId('document-month-legend-popup')).toHaveCount(0);
      await shots(page, `no-legend-${String(width)}`);
    }
  } finally {
    await context.close();
  }
});

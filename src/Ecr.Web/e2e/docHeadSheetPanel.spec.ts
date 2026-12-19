import { randomBytes } from 'node:crypto';
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type APIRequestContext, type APIResponse, type Page } from '@playwright/test';

/**
 * ✎ fx-sheet-header-ui (людина, live b89, документ «Submitted», січень, аркуш зі «Stationary Equipment», ~1866 px, темна тема):
 *  1) ліва панель «Tables of this sheet»: рядок «0 of 1 tables filled on this sheet · Issues: 1» не вміщався в 280/224 px
 *     (`white-space: nowrap`) — виходив за панель і накладався на тулбар сітки (кнопка «Undo»), число після «Issues:» не видно;
 *  2) «Discussion» і «History» стояли в одному ряду з «Issues» — мають стояти ПІД кнопками дій (Return for edits / More /
 *     Approve), праворуч, окремим рядом.
 *
 * Геометрія на РЕАЛЬНОМУ стенді (workflow `e2e-stand`, `grep: docHeadSheetPanel`), без назв шаблонів і аркушів у коді: два шаблони
 * (місячний і «рік»), погоджувач, січень подано; ширини 1366 і 1600; панель інспектора закрита й відкрита. Статус таблиць
 * підміняється запитом (одне зауваження на аркуші) — відтворює стан людини детерміновано, бо на свіжому документі їх немає.
 * Знімки (1366/1600 × light/dark) — у `DOCWF_SHOTS` або `test-results/sheet-header-shots`.
 *
 * ⛔ Без стенда файл ПАДАЄ (вхід/запити до API), а не пропускається (honesty-guard).
 */
// Не serial: перший червоний випадок не має пропускати решту (кожен випадок — окрема перевірка).
test.describe.configure({ timeout: 600_000 });

const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const Widths = [
  { width: 1366, height: 768 },
  { width: 1600, height: 900 },
] as const;
const ShotsDir = process.env['DOCWF_SHOTS'] ?? 'test-results/sheet-header-shots';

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

async function postRetry(request: APIRequestContext, url: string, data: unknown, what: string): Promise<void> {
  for (let attempt = 0; attempt < 60; attempt += 1) {
    const response = await request.post(url, { data });
    if (response.status() !== 422 || !(await response.text()).includes('recalculated')) {
      await ok(response, what);

      return;
    }
    await new Promise((resolve) => setTimeout(resolve, 2_000));
  }
  throw new Error(`${what}: документ усе ще перераховується`);
}

interface Arranged {
  readonly kind: 'monthly' | 'yearly';
  readonly documentId: number;
  readonly anchor: number;
}

/** Шаблон (рік — `YearWithMonthColumns`, інакше місячний), проєкт минулого року, документ; січень подано. */
async function arrangeDocument(request: APIRequestContext, stamp: string, year: number, yearly: boolean): Promise<Arranged> {
  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2ESP${yearly ? 'Y' : 'M'}${stamp}`, nameL10n: { en: `E2E sheet panel ${stamp}` } } }),
    'шаблон',
  );
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }),
    'версія',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  if (yearly) await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'розкладка «рік»');
  await ok(
    await request.put(`${base}/sheets/S1`, { data: { nameL10n: { en: 'Stationary Equipment' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }),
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
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: шапка аркуша' } }), 'публікація');

  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', {
      data: { code: `E2ESPP${yearly ? 'Y' : 'M'}${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 },
    }),
    'політика періодів',
  );
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy',
        code: `E2ESPPrj${yearly ? 'Y' : 'M'}${stamp}`, nameL10n: { en: `E2E sheet panel ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
        templateVersionId: version.versionId, periodPolicyId: policy.id, year,
      },
    }),
    'проєкт',
  );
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
  for (let m = 1; m <= 12; m += 1) {
    await ok(await request.get(`/api/v1/documents/${String(document.documentId)}/tables?periodKey=${String(year * 100 + m)}`), `таблиці ${String(m)}`);
  }
  await postRetry(request, `/api/v1/documents/${String(document.documentId)}/submit`, { sheetDefId, periodKey: year * 100 + 1 }, 'подання січня');

  return { kind: yearly ? 'yearly' : 'monthly', documentId: document.documentId, anchor: year * 100 + 1 };
}

let documents: Arranged[] = [];

test.beforeAll(async ({ browser }) => {
  test.setTimeout(240_000);
  const context = await browser.newContext();
  try {
    const login = await context.request.post('/api/v1/login/local', { data: { userName: Admin.userName, password: Admin.password } });
    expect(login.ok(), `вхід: ${String(login.status())}`).toBe(true);
    const stamp = `${String(Date.now())}${randomBytes(2).toString('hex')}`;
    const year = new Date().getUTCFullYear() - 1;
    documents = [await arrangeDocument(context.request, stamp, year, false), await arrangeDocument(context.request, `${stamp}y`, year, true)];
  } finally {
    await context.close();
  }
});

test.beforeEach(async ({ page }) => {
  await page.context().request.post('/api/v1/login/local', { data: { userName: Admin.userName, password: Admin.password } });
  // Стан людини: на аркуші одне зауваження, таблиця має що заповнювати («0 of 1 tables filled · Issues: 1»).
  await page.route('**/api/v1/documents/*/tables/status?*', async (route) => {
    const response = await route.fetch();
    const body = (await response.json()) as Record<string, unknown>[];
    const patched = body.map((table, index) => ({
      ...table,
      inputCells: 4,
      filledCells: 0,
      errorCount: 0,
      warningCount: index === 0 ? 1 : 0,
    }));
    await route.fulfill({ response, json: patched });
  });
});

async function open(page: Page, arranged: Arranged): Promise<void> {
  await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.anchor)}`);
  await expect(page.locator('revo-grid').first(), 'сітка не з’явилась').toBeVisible({ timeout: 90_000 });
  await expect(page.getByTestId('document-actions-pending')).toHaveCount(0, { timeout: 60_000 });
  await expect(page.getByTestId('document-approve'), 'погоджувач не бачить Approve на поданому місяці').toBeVisible({ timeout: 60_000 });
  // Аркуш з однією таблицею за замовчуванням має згорнуту панель — людина її розгортає смужкою зліва (як у стані з її знімка).
  const rail = page.getByTestId('table-navigator-rail-btn');
  if (await rail.isVisible()) await rail.click();
  await expect(page.getByTestId('table-navigator-progress'), 'рядка прогресу панелі таблиць немає').toBeVisible({ timeout: 60_000 });
  await page.waitForTimeout(1_000);
}

/** Ліва панель: рядок прогресу не обрізаний, не виходить за панель і не торкається тулбара сітки (Undo). */
async function panelProblems(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const problems: string[] = [];
    const line = document.querySelector<HTMLElement>('[data-testid="table-navigator-progress"]');
    const nav = document.querySelector<HTMLElement>('[data-testid="table-navigator"]');
    if (line === null || nav === null) return ['панелі таблиць немає'];
    const navRect = nav.getBoundingClientRect();
    // Текст по вузлах: кожен рядок тексту — всередині панелі.
    const range = document.createRange();
    range.selectNodeContents(line);
    const rects = Array.from(range.getClientRects()).filter((rect) => rect.width > 0 && rect.height > 0);
    for (const rect of rects) {
      if (rect.right > navRect.right + 0.5 || rect.left < navRect.left - 0.5) problems.push(`текст виходить за панель (${rect.right.toFixed(0)} > ${navRect.right.toFixed(0)})`);
    }
    if (line.scrollWidth > line.clientWidth + 1) problems.push(`рядок обрізано/виходить (${String(line.scrollWidth)} > ${String(line.clientWidth)})`);
    const toolbar = document.querySelector<HTMLElement>('[data-grid-toolbar]');
    const undo = Array.from(document.querySelectorAll<HTMLElement>('[data-grid-toolbar] button')).find((button) => /undo/i.test(`${button.getAttribute('aria-label') ?? ''} ${button.textContent ?? ''}`));
    for (const [name, target] of [['тулбар сітки', toolbar], ['Undo', undo ?? null]] as const) {
      if (target === null) {
        problems.push(`${name}: не знайдено`);
        continue;
      }
      const t = target.getBoundingClientRect();
      for (const rect of rects) {
        const dx = Math.min(rect.right, t.right) - Math.max(rect.left, t.left);
        const dy = Math.min(rect.bottom, t.bottom) - Math.max(rect.top, t.top);
        if (dx > 1 && dy > 1) problems.push(`текст прогресу перетинає «${name}» (${dx.toFixed(0)}×${dy.toFixed(0)} px)`);
      }
    }
    // Число зауважень видно: після «Issues:» є цифра.
    if (!/Issues:\s*\d+/i.test(line.textContent ?? '')) problems.push(`у рядку немає числа зауважень: «${line.textContent ?? ''}»`);

    return problems;
  });
}

/** Discussion і History — під кнопками дій (нижче Approve/More/Return), праворуч, без перетинів. */
async function belowProblems(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const problems: string[] = [];
    const actions = document.querySelector<HTMLElement>('[data-testid="document-actions"]');
    const discussion = document.querySelector<HTMLElement>('[data-discussion-trigger]');
    const history = Array.from(document.querySelectorAll<HTMLElement>('[data-inspector-triggers] button')).find((button) =>
      /history/i.test(button.getAttribute('aria-label') ?? ''),
    );
    const issues = document.querySelector<HTMLElement>('[data-inspector-issues]');
    if (actions === null || discussion === null || history === undefined || issues === null) {
      return [`немає елемента: actions=${String(actions !== null)} discussion=${String(discussion !== null)} history=${String(history !== undefined)} issues=${String(issues !== null)}`];
    }
    const a = actions.getBoundingClientRect();
    const buttons = Array.from(actions.querySelectorAll<HTMLElement>('button')).map((button) => button.getBoundingClientRect()).filter((r) => r.width > 0);
    const actionsBottom = Math.max(...buttons.map((r) => r.bottom));
    const actionsRight = Math.max(...buttons.map((r) => r.right));
    const d = discussion.getBoundingClientRect();
    const h = history.getBoundingClientRect();
    const i = issues.getBoundingClientRect();
    if (d.top < actionsBottom - 1) problems.push(`Discussion не під кнопками дій (top ${d.top.toFixed(0)} < ${actionsBottom.toFixed(0)})`);
    if (h.top < actionsBottom - 1) problems.push(`History не під кнопками дій (top ${h.top.toFixed(0)} < ${actionsBottom.toFixed(0)})`);
    if (Math.abs(h.right - actionsRight) > 3) problems.push(`History не вирівняно праворуч з діями (${h.right.toFixed(0)} vs ${actionsRight.toFixed(0)})`);
    if (Math.abs(d.bottom - h.bottom) > 6 && Math.abs((d.top + d.bottom) / 2 - (h.top + h.bottom) / 2) > 6) problems.push('Discussion і History не в одному ряду');
    if (d.right > h.left + 1) problems.push('Discussion накладається на History');
    if (i.top > actionsBottom - 1) problems.push('Issues теж пішов під дії (має лишитись у ряду з діями)');
    // Перетини між усіма видимими кнопками шапки.
    const all = [
      ...Array.from(actions.querySelectorAll<HTMLElement>('button')),
      issues,
      discussion,
      history,
    ].filter((element) => element.getBoundingClientRect().width > 0);
    for (let x = 0; x < all.length; x += 1) {
      for (let y = x + 1; y < all.length; y += 1) {
        const p = all[x]?.getBoundingClientRect();
        const q = all[y]?.getBoundingClientRect();
        if (p === undefined || q === undefined) continue;
        const dx = Math.min(p.right, q.right) - Math.max(p.left, q.left);
        const dy = Math.min(p.bottom, q.bottom) - Math.max(p.top, q.top);
        if (dx > 1 && dy > 1) problems.push(`«${(all[x]?.textContent ?? '').trim().slice(0, 20)}» перетинає «${(all[y]?.textContent ?? '').trim().slice(0, 20)}»`);
      }
    }
    if (a.right > document.documentElement.clientWidth + 1) problems.push('дії виходять за вікно');
    if (document.documentElement.scrollWidth > document.documentElement.clientWidth + 1) problems.push('горизонтальна прокрутка сторінки');

    return problems;
  });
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

for (const kind of ['monthly', 'yearly'] as const) {
  for (const size of Widths) {
    for (const withPanel of [false, true]) {
      test(`docHeadSheetPanel: ${kind} ${String(size.width)} ${withPanel ? 'Issues open' : 'panel closed'} — «Issues: N» in the tables panel fits, Discussion/History under the action buttons`, async ({ page }) => {
        const arranged = documents.find((candidate) => candidate.kind === kind);
        if (arranged === undefined) throw new Error('документ не підготовлено');
        await page.setViewportSize(size);
        await open(page, arranged);
        if (withPanel) {
          await page.locator('[data-inspector-issues]').click();
          await expect(page.locator('aside.ecr-insp')).toBeVisible({ timeout: 15_000 });
          await page.waitForTimeout(800);
        }
        const problems = [...(await panelProblems(page)), ...(await belowProblems(page))];
        await shots(page, `${kind}-${String(size.width)}${withPanel ? '-issues' : ''}`);
        expect(problems, problems.join('\n')).toEqual([]);
      });
    }
  }
}

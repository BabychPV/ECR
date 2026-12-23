import { randomBytes } from 'node:crypto';
import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type APIRequestContext, type APIResponse, type Browser, type BrowserContext, type Page } from '@playwright/test';
import { waitsForRecalculation } from './calcIdle';

/**
 * fx-doc-discussion-history-placement (owner, 21.12 and again 22.12 with a picture of a document WITHOUT a «Document header» row):
 *  1) «Issues» stands right after the status texts, without a gap and without the lonely vertical line;
 *  2) «Discussion» and history never take a row of their own: they are on the «Document header» row, at its right end; a document
 *     without that row has them in the status row, right after «Issues»;
 *  3) the grid does not move when the month, the statuses, the language or the panel change.
 * Replaces the place given on 19.12 («under the Approve buttons», fx-sheet-header-ui).
 *
 * Three synthetic documents: a year WITH header fields (January submitted, February returned), a year WITHOUT header fields and
 * without approval (like HSE401), a monthly one WITHOUT header fields but with approval. Pictures: `test-results/doc-head-1222`.
 * ⛔ Without a stand the file FAILS (sign-in and API calls), it does not skip (honesty-guard).
 */
test.describe.configure({ timeout: 1_500_000 });

const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const Widths = [1366, 1600, 1902] as const;
const ShotsDir = process.env['DOCWF_SHOTS'] ?? 'test-results/doc-head-1222';
/** The largest gap that still reads as «right after». */
const NextToPx = 24;

type Kind = 'header' | 'plain' | 'monthly';
interface Arranged {
  readonly kind: Kind;
  readonly documentId: number;
  readonly tableDefId: number;
  readonly year: number;
}

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

/** Submitting waits for the recalculation that creating the document has queued. */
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

async function arrangeDocument(request: APIRequestContext, stamp: string, kind: Kind): Promise<Arranged> {
  const year = new Date().getUTCFullYear() - 1;
  const yearly = kind !== 'monthly';
  const code = `${kind.slice(0, 1).toUpperCase()}${stamp}`;
  const template = await ok<{ templateId: number }>(await request.post('/api/v1/templates', { data: { code: `E2EDP${code}`, nameL10n: { en: `E2E head place ${stamp}` } } }), 'template');
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }),
    'version',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  if (yearly) await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'layout');
  if (kind === 'plain') await ok(await request.put(`${base}/workflow-mode`, { data: { workflowMode: 'None' } }), 'no approval');
  await ok(await request.put(`${base}/sheets/S1`, { data: { nameL10n: { en: 'Stationary Equipment' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
  const table = await ok<{ id: number }>(
    await request.put(`${base}/sheets/S1/tables/T1`, {
      data: { nameL10n: { en: 'Air emissions inventory' }, ordinal: 0, layoutKind: yearly ? 'MonthsInColumns' : 'Static', rowMode: 'Dynamic', maxDynamicRows: 20 },
    }),
    'table',
  );
  const column = (ordinal: number, header: string, dataType: 'String' | 'Decimal', month: number | null): Record<string, unknown> => ({
    headerL10n: { en: header }, ordinal, dataType, isRequired: false, isReadOnly: false, isHidden: false,
    precision: dataType === 'Decimal' ? 18 : null, scale: dataType === 'Decimal' ? 2 : null, defaultValue: null, displayFormat: null,
    lookupFilter: null, lookupRegistryDefId: null, styleId: null, unitId: null,
    ...(month === null ? {} : { isMonthColumn: true, monthNumber: month }),
  });
  const columns: [string, Record<string, unknown>][] = [
    ['NAME', column(0, 'Name', 'String', null)],
    ...(yearly
      ? Array.from({ length: 12 }, (_, i): [string, Record<string, unknown>] => [`M${String(i + 1).padStart(2, '0')}`, column(i + 1, `Month ${String(i + 1)}`, 'Decimal', i + 1)])
      : [['VAL', column(1, 'Value', 'Decimal', null)] as [string, Record<string, unknown>]]),
  ];
  for (const [columnCode, data] of columns) await ok(await request.put(`${base}/tables/${String(table.id)}/columns/${columnCode}`, { data }), `column ${columnCode}`);
  if (kind === 'header') {
    for (const [ordinal, field] of ['Area', 'Division'].entries()) {
      await ok(
        await request.put(`${base}/header-fields/${field}`, {
          data: { labelL10n: { en: field }, ordinal, dataType: 'String', isRequired: false, lookupRegistryDefId: null, lookupFilter: null, unitId: null, defaultValue: null },
        }),
        `header field ${field}`,
      );
    }
  }
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: place of Discussion and History' } }), 'publish');

  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', { data: { code: `E2EDPP${code}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 } }),
    'policy',
  );
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy', code: `E2EDPPrj${code}`, nameL10n: { en: `E2E head place ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
        templateVersionId: version.versionId, periodPolicyId: policy.id, year,
      },
    }),
    'project',
  );
  await ok(await request.put(`/api/v1/projects/${String(project.projectId)}/window`, { data: { offsetDays: 3600, reason: 'e2e: wide project window' } }), 'project window');
  await ok(await request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'activation');
  const structure = await ok<{ sheets: { id: number }[] }>(await request.get(`${base}/structure`), 'structure');
  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', { data: { projectId: project.projectId, sheetDefIds: structure.sheets.map((s) => s.id), templateVersionId: version.versionId } }),
    'document',
  );
  const api = `/api/v1/documents/${String(document.documentId)}`;
  for (let m = 1; m <= 12; m += 1) await ok(await request.get(`${api}/tables?periodKey=${String(year * 100 + m)}`), `tables ${String(m)}`);
  // Before the first submission: a submitted sheet locks the header.
  if (kind === 'header') {
    const header = await ok<{ version: string }>(await request.get(`${api}/header`), 'header');
    await ok(
      await request.patch(`${api}/header`, {
        data: { fields: [{ code: 'Area', isEmpty: false, value: 'Area 015' }, { code: 'Division', isEmpty: false, value: 'Contractor or Company division' }], baseVersion: header.version },
      }),
      'header values',
    );
  }
  if (kind !== 'plain') {
    const sheetDefId = structure.sheets[0]?.id ?? 0;
    for (const m of [1, 2]) await postRetry(request, `${api}/submit`, { sheetDefId, periodKey: year * 100 + m }, `submit ${String(m)}`);
    await postRetry(
      request,
      `${api}/approve`,
      { sheetDefId, periodKey: year * 100 + 2, approved: false, reason: 'Row 1 does not match the acts, please check the units of measure and the fuel rate before sending the sheet again' },
      'return February',
    );
  }
  return { kind, documentId: document.documentId, tableDefId: table.id, year };
}

async function signedIn(browser: Browser): Promise<BrowserContext> {
  const context = await browser.newContext();
  const login = await context.request.post('/api/v1/login/local', { data: { userName: Admin.userName, password: Admin.password } });
  expect(login.ok(), `sign-in: ${String(login.status())}`).toBe(true);

  return context;
}

const documents = new Map<Kind, Arranged>();
test.beforeAll(async ({ browser }) => {
  test.setTimeout(300_000);
  const context = await signedIn(browser);
  try {
    const stamp = `${String(Date.now())}${randomBytes(2).toString('hex')}`;
    for (const kind of ['header', 'plain', 'monthly'] as const) documents.set(kind, await arrangeDocument(context.request, stamp, kind));
  } finally {
    await context.close();
  }
});

/** The number of problems is the server's answer replaced: 0, 1 and 45 are needed exactly, whatever the stand calculates. */
async function withIssues(page: Page, doc: Arranged, count: () => number): Promise<void> {
  await page.route(new RegExp(`/api/v1/documents/${String(doc.documentId)}/validation\\?`), async (route) => {
    const response = await route.fetch();
    // A month nobody has validated answers 404: here it becomes a finished validation, or the button says «not validated yet».
    const body = response.ok() ? ((await response.json()) as Record<string, unknown>) : { documentId: doc.documentId, periodKey: Number(new URL(route.request().url()).searchParams.get('periodKey')) };
    const messages = Array.from({ length: count() }, (_, i) => ({
      blocksSave: false, columnCode: 'NAME', message: `Problem ${String(i + 1)}`, rowKey: `R${String(i + 1)}`, ruleCode: `E2E${String(i + 1)}`, severity: 'Error', tableDefId: doc.tableDefId,
    }));
    await route.fulfill({ status: 200, json: { ...body, validated: true, validatedAt: '2026-01-15T08:00:00Z', messages } });
  });
  await page.route(/\/api\/v1\/documents\/\d+\/calculation-issues/, async (route) => {
    const response = await route.fetch();
    await route.fulfill({ response, json: { ...((await response.json()) as Record<string, unknown>), items: [], formulaErrors: [], formulaErrorTotal: 0, sourceIssues: [] } });
  });
}

async function open(page: Page, doc: Arranged, month: number, panel: boolean): Promise<void> {
  await page.goto(`/documents/${String(doc.documentId)}?periodKey=${String(doc.year * 100 + month)}${panel ? '&panel=issues' : ''}`);
  await expect(page.locator('revo-grid').first(), 'the grid did not appear').toBeVisible({ timeout: 90_000 });
  await expect(page.getByTestId('document-actions-pending')).toHaveCount(0, { timeout: 60_000 });
  await expect(page.locator('[data-discussion-trigger]')).toBeVisible({ timeout: 30_000 });
  if (doc.kind === 'header') await expect(page.getByTestId('document-header-toggle')).toBeVisible({ timeout: 30_000 });
  if (doc.kind === 'header') {
    // A year document opens on the month that waits for a decision, whatever the address says: the month is chosen in the strip.
    const key = String(doc.year * 100 + month);
    await page.getByTestId('document-month-strip').locator(`[data-action-month="${key}"]`).click();
    await expect(page.getByTestId('document-head-month')).toHaveAttribute('data-period-key', key, { timeout: 30_000 });
    await expect(page.getByTestId('document-actions-pending')).toHaveCount(0, { timeout: 60_000 });
  }
  await page.waitForTimeout(1_200);
}

/**
 * All three widths of ONE loaded page, beginning with a different one each time: loading the page for every width cost 13 of the 19 minutes of this
 * file. Every width is still met both ways - as the width at loading and after a change of the window. `measure` runs when nothing moves any more.
 */
let turn = 0;
async function forEachWidth(page: Page, load: () => Promise<void>, measure: (width: (typeof Widths)[number]) => Promise<void>): Promise<void> {
  const first = turn;
  turn += 1;
  for (let k = 0; k < Widths.length; k += 1) {
    const width = Widths[(first + k) % Widths.length] ?? Widths[0];
    await page.setViewportSize({ width, height: 900 });
    if (k === 0) await load();
    else await settle(page);
    await measure(width);
  }
}

/** The parts of the header stand still for 300 ms. */
async function settle(page: Page): Promise<void> {
  let before = '';
  for (let still = 0, i = 0; still < 3 && i < 50; i += 1) {
    await page.waitForTimeout(100);
    const now = await page.evaluate(() =>
      ['[data-testid="document-toolbar"]', '[data-testid="document-status"]', '[data-testid="document-actions"]', '[data-inspector-issues]', '[data-discussion-trigger]', 'revo-grid']
        .map((one) => { const box = document.querySelector(one)?.getBoundingClientRect(); return box === undefined ? '' : [box.x, box.y, box.width, box.height].join(); }).join('|'));
    still = now === before ? still + 1 : 0;
    before = now;
  }
}

/** What is wrong with the places of «Issues», «Discussion» and history; empty — everything is where the owner wants it. */
async function placeProblems(page: Page, hasHeader: boolean): Promise<string[]> {
  return page.evaluate(
    ({ headerRow, nextTo }) => {
      const problems: string[] = [];
      const get = (selector: string): HTMLElement | null => document.querySelector<HTMLElement>(selector);
      const row = get('[data-testid="document-toolbar"]');
      const status = get('[data-testid="document-status"]');
      const actions = get('[data-testid="document-actions"]');
      const issues = get('[data-inspector-issues]');
      const discussion = get('[data-discussion-trigger]');
      const history = discussion?.closest('[data-inspector-triggers]')?.querySelector<HTMLElement>('button:last-of-type') ?? null;
      const toggle = get('[data-testid="document-header-toggle"]');
      if (row === null || status === null || actions === null || issues === null || discussion === null || history === null) return ['a part of the header is missing'];
      if (headerRow !== (toggle !== null)) return [`«Document header» ${toggle === null ? 'is missing' : 'is not expected'}`];
      const r = row.getBoundingClientRect();
      const i = issues.getBoundingClientRect();
      const d = discussion.getBoundingClientRect();
      const h = history.getBoundingClientRect();
      const s = status.getBoundingClientRect();
      const middle = (rect: DOMRect): number => (rect.top + rect.bottom) / 2;

      // «Issues» — right after the last visible text of the status, in the row of the actions, never cut.
      const texts = Array.from(status.children).map((child) => child.getBoundingClientRect()).filter((rect) => rect.width > 0 && rect.height > 0);
      const lastText = texts.length === 0 ? s.left : Math.min(s.right, Math.max(...texts.map((rect) => rect.right)));
      const gap = i.left - lastText;
      if (gap > nextTo) problems.push(`«Issues» stands ${gap.toFixed(0)} px after the status texts`);
      if (gap < 0) problems.push(`«Issues» lies on the status texts (${gap.toFixed(0)} px)`);
      const firstAction = actions.querySelector('button, a')?.getBoundingClientRect();
      if (firstAction !== undefined && Math.abs(middle(i) - middle(firstAction)) > 6) problems.push('«Issues» is not in the row of the actions');
      if (issues.scrollWidth > issues.clientWidth + 1) problems.push('«Issues» is cut');
      // Every text of the status is whole or not there at all; the «out of date» mark is always there.
      for (const child of Array.from(status.children)) {
        const c = child.getBoundingClientRect();
        if (c.width > 0 && c.height > 0 && c.right > s.right + 1) problems.push(`«${(child.textContent ?? '').trim().slice(0, 24)}» is cut at the edge of the status`);
      }
      const chip = get('[data-testid="calc-status-chip"]')?.getBoundingClientRect();
      if (get('[data-calc-status="stale"]') !== null && (chip === undefined || chip.width < 8 || chip.right > s.right + 1)) problems.push('«Results are out of date» is not visible');
      // No vertical line between «Issues» and the actions.
      for (const element of [issues.closest('[data-testid="document-head-tools"]'), get('[data-testid="document-right"]')]) {
        if (element === null) continue;
        const style = getComputedStyle(element);
        if (Number.parseFloat(style.borderInlineStartWidth) > 0 || Number.parseFloat(style.borderInlineEndWidth) > 0) problems.push('a lonely vertical line beside «Issues»');
      }

      // «Discussion» and history — one after another, never a row of their own.
      if (Math.abs(middle(d) - middle(h)) > 4 || d.right > h.left + 1) problems.push('«Discussion» and history are not side by side');
      if (toggle !== null) {
        const t = toggle.getBoundingClientRect();
        if (Math.abs(middle(d) - middle(t)) > 6) problems.push(`«Discussion» is not on the «Document header» row (${middle(d).toFixed(0)} against ${middle(t).toFixed(0)})`);
        if (Math.abs(h.right - r.right) > 3) problems.push(`history is not at the right end (${h.right.toFixed(0)} against ${r.right.toFixed(0)})`);
        if (d.left < t.right - 1) problems.push('«Discussion» lies on «Document header»');
      } else {
        if (Math.abs(middle(d) - middle(i)) > 4) problems.push('«Discussion» is not in the row of «Issues»');
        if (d.left - i.right > nextTo || d.left < i.right - 1) problems.push(`«Discussion» is not right after «Issues» (${(d.left - i.right).toFixed(0)} px)`);
      }

      // Nothing lies on anything, nothing leaves the row or the window.
      const all = [...Array.from(actions.querySelectorAll<HTMLElement>('button, a')), issues, discussion, history].filter((element) => element.getBoundingClientRect().width > 0);
      all.forEach((one, x) => {
        const p = one.getBoundingClientRect();
        if (p.left < r.left - 1 || p.right > r.right + 1) problems.push(`«${(one.textContent ?? '').trim().slice(0, 20)}» leaves the row`);
        for (const other of all.slice(x + 1)) {
          const q = other.getBoundingClientRect();
          if (Math.min(p.right, q.right) - Math.max(p.left, q.left) > 1 && Math.min(p.bottom, q.bottom) - Math.max(p.top, q.top) > 1) {
            problems.push(`«${(one.textContent ?? '').trim().slice(0, 20)}» lies on «${(other.textContent ?? '').trim().slice(0, 20)}»`);
          }
        }
      });
      if (document.documentElement.scrollWidth > document.documentElement.clientWidth + 1) problems.push('horizontal page scroll');

      return problems;
    },
    { headerRow: hasHeader, nextTo: NextToPx },
  );
}

/** Height from the top of the status row to the grid, without the rows that appear with a reason (a returned sheet, a check). */
async function headHeight(page: Page): Promise<number> {
  return page.evaluate(() => {
    const top = (selector: string): number => document.querySelector(selector)?.getBoundingClientRect().top ?? Number.NaN;
    const rows = document.querySelector('[data-testid="document-head-rows"]')?.getBoundingClientRect().height ?? 0;

    return Math.round((top('revo-grid') - top('[data-testid="document-toolbar"]') - rows) * 10) / 10;
  });
}

async function shots(page: Page, name: string): Promise<void> {
  mkdirSync(ShotsDir, { recursive: true });
  const html = page.locator('html');
  const original = await html.getAttribute('data-mantine-color-scheme');
  for (const scheme of ['light', 'dark'] as const) {
    await page.evaluate((value) => document.documentElement.setAttribute('data-mantine-color-scheme', value), scheme);
    await page.waitForTimeout(250);
    await page.screenshot({ path: path.join(ShotsDir, `${name}-${scheme}.png`) });
  }
  await page.evaluate((value) => document.documentElement.setAttribute('data-mantine-color-scheme', value ?? 'light'), original);
}

async function setLanguage(page: Page, language: string | null): Promise<void> {
  const response =
    language === null
      ? await page.request.delete('/api/v1/me/preferences/language')
      : await page.request.put('/api/v1/me/preferences/language', { data: JSON.stringify(language), headers: { 'Content-Type': 'application/json' } });
  expect([200, 204, 404], `language: ${String(response.status())}`).toContain(response.status());
}

for (const kind of ['header', 'plain', 'monthly'] as const) {
  test(`docHeadDiscussionPlace: ${kind} — «Issues» after the texts, «Discussion» and history in their row; 0, 1, 45 issues × 1366/1600/1902 × panel (AC-1, AC-2, AC-U)`, async ({ browser }) => {
    const doc = documents.get(kind);
    if (doc === undefined) throw new Error('the document is not arranged');
    const context = await signedIn(browser);
    try {
      const page = await context.newPage();
      let count = 0;
      await withIssues(page, doc, () => count);
      for (const issues of [0, 1, 45]) {
        count = issues;
        for (const panel of [false, true]) {
          await forEachWidth(page, () => open(page, doc, 1, panel), async (width) => {
            const where = `${kind} ${String(width)} px, ${String(issues)} issues, panel ${panel ? 'open' : 'closed'}`;
            await expect(page.locator('[data-inspector-issues]'), where).toHaveAttribute('data-inspector-issues', String(issues), { timeout: 15_000 });
            expect.soft(await placeProblems(page, kind === 'header'), where).toEqual([]);
            if (issues !== 1) await shots(page, `${kind}-${String(width)}-${String(issues)}${panel ? '-panel' : ''}`);
          });
        }
      }
      if (kind === 'header') {
        // The expanded header keeps the same row; a returned month has its banner between the two rows.
        await page.setViewportSize({ width: 1366, height: 900 });
        await open(page, doc, 1, false);
        await page.getByTestId('document-header-toggle').click();
        await expect(page.getByTestId('document-header-toggle')).toHaveAttribute('aria-expanded', 'true');
        await page.waitForTimeout(600);
        expect.soft(await placeProblems(page, true), 'expanded header').toEqual([]);
        await shots(page, 'header-1366-expanded');
      }
      if (kind !== 'plain') {
        await forEachWidth(page, () => open(page, doc, 2, false), async (width) => {
          // A year document names the reason only for the month the page is anchored to, not for one chosen in the strip: there the state
          // alone is checked.
          if (kind === 'monthly') await expect(page.getByTestId('document-head-rows')).toContainText('does not match the acts', { timeout: 30_000 });
          else await expect(page.getByTestId('document-head-status')).toHaveAttribute('data-status', 'Rejected', { timeout: 30_000 });
          expect.soft(await placeProblems(page, kind === 'header'), `returned, ${String(width)} px`).toEqual([]);
          await shots(page, `${kind}-${String(width)}-returned`);
        });
      }
    } finally {
      await context.close();
    }
  });

  test(`docHeadDiscussionPlace: ${kind} — the grid stays: months, statuses, en/ru/kz × 1366/1600/1902 × panel (AC-3)`, async ({ browser }) => {
    const doc = documents.get(kind);
    if (doc === undefined) throw new Error('the document is not arranged');
    const context = await signedIn(browser);
    const page = await context.newPage();
    try {
      let count = 0;
      let stale = false;
      await withIssues(page, doc, () => count);
      await page.route(/\/api\/v1\/documents\/\d+\/calc-status/, async (route) => {
        const response = await route.fetch();
        const body = (await response.json()) as Record<string, unknown>;
        await route.fulfill({ response, json: { ...body, activeJobs: [], ...(stale ? { resultsStale: true, resultsStaleSince: '2026-01-15T08:00:00Z' } : {}) } });
      });
      const moved: string[] = [];
      for (const language of ['en', 'ru', 'kz'] as const) {
        await setLanguage(page, language);
        const heights = new Map<number, [string, number][]>(Widths.map((width) => [width, []]));
        for (const panel of [false, true]) {
          for (const [state, month, issues, out] of [['submitted', 1, 0, false], ['returned', 2, 45, false], ['draft', 3, 1, false], ['draft out of date', 3, 45, true]] as const) {
            count = issues;
            stale = out;
            await forEachWidth(page, () => open(page, doc, month, panel), async (width) => {
              const where = `${kind} ${language} ${String(width)} px, ${state}, panel ${panel ? 'open' : 'closed'}`;
              if (kind !== 'plain') {
                const status = expect(page.getByTestId('document-head-status'), where);
                if (state === 'submitted') await status.toHaveAttribute('data-status', 'Submitted', { timeout: 30_000 });
                else if (state === 'returned') await status.toHaveAttribute('data-status', 'Rejected', { timeout: 30_000 });
                else await status.not.toHaveAttribute('data-status', /Submitted|Rejected/, { timeout: 30_000 });
              }
              heights.get(width)?.push([where, await headHeight(page)]);
              expect.soft(await placeProblems(page, kind === 'header'), where).toEqual([]);
              if (out) await expect(page.locator('[data-calc-status="stale"]'), `${where}: the calculation is out of date`).toBeVisible({ timeout: 15_000 });
              if (out && panel && language === 'ru') await shots(page, `${kind}-${String(width)}-ru-45-panel`);
            });
          }
        }
        for (const ofWidth of heights.values()) {
          expect(ofWidth.length, 'states measured at one width').toBe(8);
          const base = ofWidth[0]?.[1] ?? Number.NaN;
          for (const [where, height] of ofWidth) if (!(Math.abs(height - base) <= 1)) moved.push(`${where}: ${String(base)} -> ${String(height)}`);
        }
      }
      expect(moved, `the grid moved: ${moved.join(' | ')}`).toEqual([]);
    } finally {
      await setLanguage(page, null);
      await context.close();
    }
  });
}

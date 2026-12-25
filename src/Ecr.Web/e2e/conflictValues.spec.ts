import { expect, test, type APIRequestContext, type Locator, type Page } from '@playwright/test';
import { ok } from './missingInputsFixture';
import { signIn } from './multiSheet';

/**
 * 22.12, live copy: in the inspector the conflict read «yours 22, theirs 1» - the other person's value was 11. A person decides
 * between two values, so the rule is: such a value is never cut in a way that reads as another one.
 *
 * Real conflicts (the other save goes through the API after the page has read the table), a number, a date, a text of 300
 * characters, an emptied cell and a list entry in one panel, en/ru/kz × 1366 and 1600 px; then the import preview.
 * Measured: every character of the panel lies inside every box that hides its overflow, and inside the window.
 * ⛔ Without a stand the file FAILS (sign-in and API calls), it does not skip (honesty-guard).
 */
test.describe.configure({ timeout: 600_000 });

const Languages = ['en', 'ru', 'kz'] as const;
const Widths = [1366, 1600] as const;
const Shots = 'test-results/conflict-values';

const TheirText = `Their remark: ${'measured again after the calibration of the flow meter, '.repeat(6)}`.slice(0, 299) + '.';
const MyText = `My remark: ${'taken from the shift log without a correction for pressure, '.repeat(6)}`.slice(0, 299) + '.';
const Unbroken = 'W'.repeat(300);

interface World {
  readonly documentId: number;
  readonly periodKey: number;
  readonly instanceId: number;
  readonly entries: { readonly start: number; readonly theirs: number; readonly mine: number };
}

type Cells = Record<string, string | number | null>;

function column(ordinal: number, code: string, dataType: string, lookupRegistryDefId: number | null): Record<string, unknown> {
  return {
    headerL10n: { en: code }, ordinal, dataType, isRequired: false, isReadOnly: false, isHidden: false, precision: null, scale: null,
    defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId, styleId: null, unitId: null,
  };
}

async function arrange(api: APIRequestContext): Promise<World> {
  const stamp = String(Date.now());
  const registry = `E2ECV_${stamp}`;
  await ok(await api.post('/api/v1/registries', { data: { code: registry, nameL10n: { en: `E2E conflict values ${stamp}` }, isTemporal: false } }), 'registry');
  const registryDefId = (await ok<{ id: number }>(await api.get(`/api/v1/registries/${registry}/definition`), 'registry definition')).id;
  const entry = async (code: string, name: string): Promise<number> =>
    (await ok<{ id: number }>(
      await api.post(`/api/v1/registries/${registry}/entries`, {
        data: { registryDefId, code, display: { values: { en: name, ru: name, kz: name } }, parentEntryId: null, levelCode: null, values: {} },
      }),
      `entry ${code}`,
    )).id;
  const entries = { start: await entry('START', 'Running'), theirs: await entry('THEIRS', 'Out of service'), mine: await entry('MINE', 'In reserve') };

  const template = await ok<{ templateId: number }>(
    await api.post('/api/v1/templates', { data: { code: `E2ECv${stamp}`, nameL10n: { en: `E2E conflict values ${stamp}` } } }), 'template');
  const version = await ok<{ versionId: number }>(
    await api.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }), 'version');
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(await api.put(`${base}/sheets/S1`, { data: { nameL10n: { en: 'Sheet 1' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }), 'sheet');
  const table = await ok<{ id: number }>(
    await api.put(`${base}/sheets/S1/tables/T1`, {
      data: { nameL10n: { en: 'Readings' }, ordinal: 0, layoutKind: 'Static', rowMode: 'Dynamic', maxDynamicRows: 50 },
    }), 'table');
  for (const [index, [code, dataType]] of ([['NUM', 'Decimal'], ['DAY', 'Date'], ['NOTE', 'String'], ['GONE', 'Decimal'], ['STATE', 'Lookup']] as const).entries()) {
    await ok(
      await api.put(`${base}/tables/${String(table.id)}/columns/${code}`, { data: column(index, code, dataType, dataType === 'Lookup' ? registryDefId : null) }),
      `column ${code}`);
  }
  await ok(await api.post(`${base}/publish`, { data: { reason: 'e2e: conflict values' } }), 'publish');

  const policies = await ok<{ id: number; code: string }[]>(await api.get('/api/v1/projects/period-policies'), 'policies');
  const project = await ok<{ projectId: number }>(
    await api.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy', // AC-35: a new project starts in owner mode; this world relies on role grants
        code: `E2ECvPrj${stamp}`, nameL10n: { en: `E2E conflict values ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
        templateVersionId: version.versionId, periodPolicyId: (policies.find((p) => p.code === 'ECR-Standard') ?? policies[0])?.id,
        year: new Date().getUTCFullYear(),
      },
    }), 'project');
  await ok(await api.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'activation');
  const structure = await ok<{ sheets: { id: number }[] }>(await api.get(`${base}/structure`), 'structure');
  const document = await ok<{ documentId: number }>(
    await api.post('/api/v1/documents', {
      data: { projectId: project.projectId, sheetDefIds: structure.sheets.map((s) => s.id), templateVersionId: version.versionId },
    }), 'document');
  const calendar = await ok<{ periods: { periodKey: number; state: string }[] }>(
    await api.get(`/api/v1/projects/${String(project.projectId)}/periods`), 'calendar');
  const periodKey = (calendar.periods.find((p) => p.state === 'Open') ?? calendar.periods[0])?.periodKey ?? 0;
  const url = `/api/v1/documents/${String(document.documentId)}`;
  const tables = await ok<{ tableInstanceId: number }[]>(await api.get(`${url}/tables?periodKey=${String(periodKey)}`), 'tables');
  const instanceId = tables[0]?.tableInstanceId ?? 0;
  await ok(await api.post(`${url}/rows`, { data: { tableInstanceId: instanceId, rowKey: null } }), 'row');

  return { documentId: document.documentId, periodKey, instanceId, entries };
}

/** The other person's save: from the versions of this moment. */
async function save(api: APIRequestContext, world: World, cells: Cells): Promise<void> {
  const url = `/api/v1/documents/${String(world.documentId)}`;
  const slice = await ok<{ rows: { rowKey: string; rowVersion: string }[] }>(await api.get(`${url}/tables/${String(world.instanceId)}`), 'slice');
  const row = slice.rows[0];
  await ok(
    await api.patch(`${url}/cells`, {
      data: {
        tableInstanceId: world.instanceId, periodKey: world.periodKey, origin: 'UserEdit',
        rows: [{
          rowKey: row?.rowKey, baseVersion: row?.rowVersion,
          cells: Object.entries(cells).map(([columnCode, value]) => ({ columnCode, value, isEmpty: false })),
        }],
      },
    }), 'save');
}

/** Paste into the selected cell and to the right of it. */
async function paste(page: Page, values: readonly string[]): Promise<void> {
  await page.evaluate((text) => {
    const anchor = window.getSelection()?.anchorNode ?? null;
    const target = anchor === null ? (document.activeElement ?? document.body) : anchor instanceof Element ? anchor : (anchor.parentElement ?? document.body);
    const data = new DataTransfer();
    data.setData('text/plain', text);
    target.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
  }, values.join('\t'));
}

/** Pieces of the text of `root` that stand out of a box hiding its overflow, or out of the window. */
async function cutPieces(root: Locator): Promise<string[]> {
  return root.evaluate((element) => {
    const found: string[] = [];
    const walker = document.createTreeWalker(element, NodeFilter.SHOW_TEXT);
    for (let node = walker.nextNode(); node !== null; node = walker.nextNode()) {
      const text = node.textContent ?? '';
      if (text.trim() === '') continue;
      const range = document.createRange();
      range.selectNodeContents(node);
      const right = Math.max(...[...range.getClientRects()].map((r) => r.right));
      let edge = window.innerWidth;
      for (let box = node.parentElement; box !== null; box = box.parentElement) {
        if (getComputedStyle(box).overflowX !== 'visible') edge = Math.min(edge, box.getBoundingClientRect().right);
      }
      if (right > edge + 0.5) found.push(`${text.slice(0, 40)}: ${right.toFixed(1)} > ${edge.toFixed(1)}`);
    }

    return found;
  });
}

/**
 * fx-message-bar-covers-inspector: what stands under the message bar, after the person has scrolled to it: every value and button of the
 * panel, the end of the table card and the last item of the menu. Also a line that starts with a comma, and «Row Row 1».
 */
async function covered(page: Page, panel: Locator): Promise<string[]> {
  const found: string[] = [];
  const bar = page.getByTestId('document-notice-line');
  if ((await bar.getAttribute('data-floating')) !== 'true') return ['the message bar is not there: nothing is measured'];
  const under = async (target: Locator, name: string): Promise<void> => {
    await target.evaluate((element) => element.scrollIntoView({ block: 'end' }));
    const a = await target.boundingBox();
    const b = await bar.boundingBox();
    if (a === null || b === null) return void found.push(`${name}: not on the screen`);
    if (Math.min(a.x + a.width, b.x + b.width) - Math.max(a.x, b.x) > 1 && Math.min(a.y + a.height, b.y + b.height) - Math.max(a.y, b.y) > 1) {
      found.push(`${name}: under the message bar (bottom ${(a.y + a.height).toFixed(0)}, bar from ${b.y.toFixed(0)})`);
    }
    if (a.y + a.height > (page.viewportSize()?.height ?? 0) + 1) found.push(`${name}: cannot be scrolled into the window`);
  };
  await under(panel.locator('[data-conflict-cell]').last(), 'last value');
  await under(panel.getByTestId('grid-conflict-keep'), '«Keep mine»');
  await under(panel.getByTestId('grid-conflict-discard'), '«Discard mine»');
  await under(page.getByTestId('grid-status-bar').first(), 'status line under the table');
  await under(page.locator('nav').locator('button:visible, a:visible').last(), 'last item of the menu');
  found.push(
    ...(await panel.evaluate((element) => {
      const problems: string[] = [];
      for (const item of Array.from(element.querySelectorAll('[data-conflict-cell]'))) {
        const text = (item as HTMLElement).innerText;
        if (/^(Row Row|Строка Строка|Жол Жол)/.test(text)) problems.push(`the word is said twice: ${text.slice(0, 20)}`);
        const walker = document.createTreeWalker(item, NodeFilter.SHOW_TEXT);
        for (let node = walker.nextNode(); node !== null; node = walker.nextNode()) {
          const own = node.textContent ?? '';
          const at = own.search(/\S/);
          if (at < 0 || !/[,.;]/.test(own.charAt(at))) continue;
          const range = document.createRange();
          range.setStart(node, at);
          range.setEnd(node, at + 1);
          const mark = range.getBoundingClientRect();
          if (mark.left - item.getBoundingClientRect().left < 4) problems.push(`a line starts with «${own.charAt(at)}»`);
        }
      }

      return problems;
    })),
  );

  return found;
}

/** One message in the bar, then three: Issues and History end above it, whatever its height. */
async function panelsAboveBar(page: Page): Promise<string[]> {
  const found: string[] = [];
  const bar = page.getByTestId('document-notice-line');
  const heights: number[] = [];
  await page.locator('[data-inspector-issues]').click();
  const tabs = page.locator('aside[data-inspector] [role="tab"]');
  for (const messages of [1, 3]) {
    // Two more messages of the same kind: what is measured is the place the bar leaves, not where the messages come from.
    if (messages === 3) {
      await bar.locator('.ecr-notice-list').evaluate((list) => {
        const own = list.firstElementChild;
        if (own !== null) list.append(own.cloneNode(true), own.cloneNode(true));
      });
    }
    for (const [index, tab] of (['issues', 'history'] as const).entries()) {
      await tabs.nth(index).click();
      const aside = page.locator(`aside[data-inspector="${tab}"]`);
      await expect(aside).toBeVisible();
      await page.waitForTimeout(300);
      const a = await aside.boundingBox();
      const b = await bar.boundingBox();
      if (a === null || b === null) {
        found.push(`${tab}, ${String(messages)} message(s): not on the screen`);
        continue;
      }
      heights.push(b.height);
      if (a.y + a.height > b.y + 1 && a.x < b.x + b.width && b.x < a.x + a.width) {
        found.push(`${tab}, ${String(messages)} message(s): the panel ends at ${a.y + a.height}, the bar begins at ${b.y}`);
      }
      await page.screenshot({ path: `${Shots}/panel-${tab}-${String(messages)}-${String(page.viewportSize()?.width)}.png` });
    }
  }
  if ((heights[2] ?? 0) <= (heights[0] ?? 0)) found.push(`three messages did not make the bar higher: ${heights.join(', ')}`);

  return found;
}

test('conflictValues: every kind of value is readable whole in the conflict panel - en/ru/kz × 1366/1600', async ({ page: admin, browser }) => {
  await signIn(admin);
  const world = await arrange(admin.request);
  const state = await admin.context().storageState();
  const cut: string[] = [];
  let round = 0;
  try {
    for (const language of Languages) {
      const answer = await admin.request.put('/api/v1/me/preferences/language', { headers: { 'Content-Type': 'application/json' }, data: JSON.stringify(language) });
      expect(answer.ok(), `language ${language}`).toBe(true);
      for (const width of Widths) {
        round += 1;
        await save(admin.request, world, { NUM: 5, DAY: '2026-01-01', NOTE: 'start', GONE: 5, STATE: world.entries.start });
        const context = await browser.newContext({ storageState: state, viewport: { width, height: 900 } });
        const page = await context.newPage();
        await page.goto(`/documents/${String(world.documentId)}?periodKey=${String(world.periodKey)}`);
        const first = page.locator('revo-grid').first().locator('revogr-data[type="rgRow"] .rgCell').first();
        await expect(first).toBeVisible({ timeout: 60_000 });
        await page.waitForTimeout(1_000);

        await save(admin.request, world, { NUM: 1100 + round, DAY: '2026-02-02', NOTE: TheirText, GONE: null, STATE: world.entries.theirs });
        await first.click();
        const refused = page.waitForResponse((r) => r.request().method() === 'PATCH' && r.url().includes('/cells'), { timeout: 30_000 });
        // The entry by its name, as a person copies it: a bare number is no longer taken for the inner number of an entry.
        await paste(page, [String(2200 + round), '2026-03-03', MyText, '77', 'In reserve']);
        expect((await refused).status(), 'the save must meet the conflict').toBe(409);

        await page.getByTestId('notice-conflict-review').click();
        const panel = page.getByTestId('grid-conflict');
        await expect(panel).toBeVisible({ timeout: 15_000 });
        await expect(panel.locator('[data-conflict-cell]')).toHaveCount(5);
        await page.waitForTimeout(500);
        const name = `${language}-${String(width)}`;
        await page.screenshot({ path: `${Shots}/${name}.png` });
        cut.push(...(await cutPieces(panel)).map((piece) => `${name} ${piece}`));
        cut.push(...(await covered(page, panel)).map((piece) => `${name} ${piece}`));

        // A list entry by its name, as in the cell.
        const item = (code: string): Locator => panel.locator(`[data-conflict-cell$=":${code}"]`);
        expect.soft(await item('NUM').innerText(), name).toContain(String(1100 + round));
        expect.soft(await item('STATE').innerText(), name).toContain('Out of service');
        expect.soft(await item('STATE').innerText(), name).toContain('In reserve');

        // Long texts open in full by the keyboard.
        const long = item('NOTE').getByRole('button');
        expect.soft(await long.count(), `${name}: both long texts can be opened`).toBe(2);
        if ((await long.count()) === 2) {
          await expect(long.nth(1)).toHaveAttribute('title', TheirText);
          await long.nth(1).focus();
          await page.keyboard.press('Enter');
          await expect(item('NOTE')).toContainText(TheirText);
          cut.push(...(await cutPieces(panel)).map((piece) => `${name} opened ${piece}`));
          cut.push(...(await covered(page, panel)).map((piece) => `${name} opened ${piece}`));
          await page.screenshot({ path: `${Shots}/${name}-opened.png` });
        }

        if (language === 'kz') {
          cut.push(...(await panelsAboveBar(page)).map((piece) => `${name} ${piece}`));
          await context.close();
          continue;
        }
        await page.getByTestId('grid-conflict-discard').click();
        await expect(panel).toBeHidden({ timeout: 15_000 });
        await context.close();
      }
    }
    expect(cut, cut.join(' | ')).toEqual([]);
  } finally {
    await admin.request.put('/api/v1/me/preferences/language', { headers: { 'Content-Type': 'application/json' }, data: JSON.stringify('en') });
  }
});

test('conflictValues: both values are readable whole in the import preview - 1366/1600', async ({ page: admin, browser }) => {
  await signIn(admin);
  const world = await arrange(admin.request);
  const state = await admin.context().storageState();
  const cut: string[] = [];
  for (const width of Widths) {
    const context = await browser.newContext({ storageState: state, viewport: { width, height: 900 } });
    const page = await context.newPage();
    // Only the answer of the preview is made up: what is measured is the dialog.
    const row = { rowKey: 'R1', tableCode: 'T1', tableNameL10n: { values: { en: 'Readings' } } };
    await page.route('**/import/preview', (route) =>
      route.fulfill({
        json: {
          previewToken: 'e2e', conflicts: [], warnings: null,
          changes: [
            { ...row, rowKey: 'R2', columnCode: 'NUM', oldValue: '11.0000000000000000', newValue: '22' },
            { ...row, rowKey: 'R2', columnCode: 'NOTE', oldValue: TheirText, newValue: Unbroken },
          ],
          rejected: ['NUM', 'NOTE'].map((columnCode) => ({
            ...row, columnCode, reasonCode: 'ECR-CELL-0409', message: 'changed', messageKey: 'err.ECR-CELL-0409.importRowChangedSinceExport', excelCell: 'A3',
          })),
          overwritable: [
            { ...row, columnCode: 'NUM', oldValue: '-123456789012345678.1234567890123456', newValue: '11' },
            { ...row, columnCode: 'NOTE', oldValue: Unbroken, newValue: MyText },
          ],
        },
      }));
    await page.goto(`/documents/${String(world.documentId)}?periodKey=${String(world.periodKey)}`);
    await expect(page.locator('revo-grid').first()).toBeVisible({ timeout: 60_000 });
    await page.locator('input[type="file"][accept=".xlsx"]').setInputFiles({
      name: 'book.xlsx', mimeType: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet', buffer: Buffer.from('e2e'),
    });
    const dialog = page.getByRole('dialog');
    await expect(dialog.getByTestId('import-conflict-row')).toBeVisible({ timeout: 30_000 });
    await page.waitForTimeout(500);
    await page.screenshot({ path: `${Shots}/import-${String(width)}.png` });
    for (const table of await dialog.getByRole('table').all()) cut.push(...(await cutPieces(table)).map((piece) => `${String(width)} ${piece}`));
    await context.close();
  }
  expect(cut, cut.join(' | ')).toEqual([]);
});

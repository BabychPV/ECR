import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { submitWhenRecalcDone } from './calcIdle';
import { signIn } from './multiSheet';
import { arrange, createEditor, Editor, editorContext, recalculate, type Arranged } from './missingInputsFixture';

/**
 * ✎ integ-fx-grid-requests (картка doc-header-banner-jump, A-10 тестера full-1206): (1) банер помилки збереження НЕ зсуває сітку
 * (було +58 px); (2) відкритий інспектор на 1366 не переносить шапку документа в 3 рядки й не прибирає рядок статусу під сіткою.
 * Цифри — у виводі тесту. Запуск: workflow `e2e-stand` з `grep: docHeaderBannerJump`. Знімки — у `DOCWF_SHOTS` (локально).
 * ⛔ Без стенда файл ПАДАЄ (вхід/запити до API), а не пропускається (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });

const cellAt = (page: Page, col: number, row: number) =>
  page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="${String(col)}"][data-rgrow="${String(row)}"]`);

async function shot(page: Page, name: string): Promise<void> {
  // Без DOCWF_SHOTS знімки лягають у test-results/ - workflow `e2e-stand` вивантажує його артефактом (знімки з CI).
  const dir = process.env['DOCWF_SHOTS'] ?? 'test-results/doc-header-shots';
  if (dir.length === 0) return;
  mkdirSync(dir, { recursive: true });
  for (const width of [1366, 1600]) {
    await page.setViewportSize({ width, height: 900 });
    await page.waitForTimeout(500);
    await page.screenshot({ path: path.join(dir, `${name}-${String(width)}.png`) });
  }
  await page.setViewportSize({ width: 1366, height: 900 });
  await page.waitForTimeout(300);
}

const gridTop = async (page: Page): Promise<number> => Math.round((await page.locator('revo-grid').first().boundingBox())!.y * 10) / 10;

async function arranged(page: Page, browser: import('@playwright/test').Browser, created: { roleId: number; userId: number }): Promise<Arranged> {
  const ids = await createEditor(page, browser);
  created.roleId = ids.roleId;
  created.userId = ids.userId;
  const editor = await editorContext(browser, Editor.password);
  try {
    return await arrange(page, editor.request);
  } finally {
    await editor.close();
  }
}

test('doc-header-banner-jump: the save-error banner does not move the grid (A-10)', async ({ page, browser }) => {
  await signIn(page);
  await page.setViewportSize({ width: 1366, height: 900 });
  const created = { roleId: 0, userId: 0 };
  try {
    const doc = await arranged(page, browser, created);
    await page.goto(`/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}`);
    await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
    await page.waitForTimeout(1_500);
    const before = await gridTop(page);
    await shot(page, 'banner-before-error');

    await page.route('**/api/v1/documents/*/cells', (route) =>
      route.request().method() === 'PATCH'
        ? route.fulfill({ status: 400, contentType: 'application/problem+json', json: { type: 'about:blank', title: 'Refused', status: 400, detail: 'The server refused the edit', code: 'ECR-VAL-0400' } })
        : route.continue(),
    );
    await cellAt(page, 0, 0).click();
    await page.keyboard.type('9');
    await page.keyboard.press('Enter');
    const banner = page.locator('[data-testid="notice-save-error"], [role="alert"]:has-text("not saved"), [role="alert"]:has-text("Refused")').first();
    await expect(banner, 'банер помилки збереження не з\'явився').toBeVisible({ timeout: 15_000 });
    await page.waitForTimeout(800);
    const after = await gridTop(page);
    console.log(`A-10 save-error banner: grid top before=${String(before)} after=${String(after)} shift=${String(Math.abs(after - before))}px`);
    await shot(page, 'banner-after-error');
    expect(Math.abs(after - before), 'банер помилки збереження зсунув сітку').toBeLessThanOrEqual(1);
  } finally {
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});

test('doc-header-banner-jump: the open inspector at 1366 keeps the document header compact and the grid status row (A-10)', async ({ page, browser }) => {
  await signIn(page);
  await page.setViewportSize({ width: 1366, height: 900 });
  const created = { roleId: 0, userId: 0 };
  try {
    const doc = await arranged(page, browser, created);
    const url = `/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}`;
    const measure = async (): Promise<{ headRow: number; toolbar: number; lines: number; grid: number; hint: number; hintShown: boolean; hintsBottom: number; triggersTop: number; hintsRight: number; triggersLeft: number }> =>
      page.evaluate(() => {
        const rect = (selector: string): DOMRect | undefined => document.querySelector(selector)?.getBoundingClientRect();
        const height = (selector: string): number => Math.round((rect(selector)?.height ?? -1) * 10) / 10;
        const grid = rect('revo-grid')?.top ?? -1;
        // Рядки шапки = різні верхи прямих дітей рядка шапки й панелі дій (ряд кнопок/чипів, що переноситься).
        const tops = new Set<number>();
        for (const el of document.querySelectorAll('[data-testid="document-toolbar"] [data-testid="document-status"] > *, [data-testid="document-toolbar"] [data-testid="document-actions"], .ecr-doc-headrow > *')) {
          const r = el.getBoundingClientRect();
          if (r.width > 0 && r.height > 0) tops.add(Math.round(r.top / 8));
        }
        const hint = document.querySelector('[data-grid-key-hint] .ecr-keyhint-text');

        return {
          headRow: height('.ecr-doc-headrow'),
          toolbar: height('[data-testid="document-toolbar"]'),
          lines: tops.size,
          grid: Math.round(grid * 10) / 10,
          hint: Math.round(hint?.getBoundingClientRect().width ?? 0),
          hintShown: hint !== null && hint.getBoundingClientRect().width > 0,
          // Підказки подання (An earlier period…) - поза потоком під кнопкою подання; рядок Issues/Discussion/History - [data-inspector-triggers].
          hintsBottom: Math.round((rect('.ecr-submit-hints')?.bottom ?? -1) * 10) / 10,
          hintsRight: Math.round((rect('.ecr-submit-hints')?.right ?? -1) * 10) / 10,
          triggersTop: Math.round((rect('[data-inspector-triggers]')?.top ?? -1) * 10) / 10,
          triggersLeft: Math.round((rect('[data-inspector-triggers]')?.left ?? -1) * 10) / 10,
        };
      });

    // Діагностика (doc-header-1366-2): стек елементів над сіткою - попередні сиблінги предків revo-grid з висотою.
    const stack = (): Promise<string[]> =>
      page.evaluate(() => {
        const out: string[] = [];
        let node: Element | null = document.querySelector('revo-grid');
        while (node !== null && node.parentElement !== null && node.tagName !== 'BODY') {
          for (let sib = node.previousElementSibling; sib !== null; sib = sib.previousElementSibling) {
            const r = sib.getBoundingClientRect();
            if (r.height > 0) out.push(`${sib.tagName.toLowerCase()}${sib.className ? '.' + String(sib.className).split(' ').slice(0, 2).join('.') : ''}[${sib.getAttribute('data-testid') ?? sib.getAttribute('data-grid-key-hint') ?? ''}] top=${String(Math.round(r.top))} h=${String(Math.round(r.height))}`);
          }
          node = node.parentElement;
        }

        return out.reverse();
      });
    await page.goto(url);
    await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
    await page.waitForTimeout(1_500);
    const closed = await measure();
    console.log(`A-10 stack closed: ${JSON.stringify(await stack())}`);
    await shot(page, 'inspector-closed');

    await page.goto(`${url}&panel=issues`);
    await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
    await page.waitForTimeout(1_500);
    const open = await measure();
    console.log(`A-10 stack open: ${JSON.stringify(await stack())}`);
    await shot(page, 'inspector-open');
    console.log(`A-10 inspector 1366: closed=${JSON.stringify(closed)} open=${JSON.stringify(open)} gridTopShift=${String(Math.abs(open.grid - closed.grid))}px`);

    // Шапка з інспектором (1366): рядок стану + рядок дій = два рядки (було три), підказка клавіш під сіткою видима й не порожня.
    const lineHeight = 36;
    expect(open.toolbar, 'шапка документа з інспектором вища за два рядки').toBeLessThanOrEqual(2 * lineHeight + 8);
    expect(open.hintShown, 'підказка клавіш зникла при відкритому інспекторі').toBe(true);
    expect(open.hint, 'підказка клавіш обрізана до нуля').toBeGreaterThan(120);
    // ✎ doc-header-1366-2 AC-1: відкриття інспектора не зсуває верх сітки більш ніж на 4 px (було 56: заголовок сітки й рядок статусу).
    expect(Math.abs(open.grid - closed.grid), 'відкриття інспектора зсунуло верх сітки').toBeLessThanOrEqual(4);
    // ✎ doc-header-1366-2 AC-2: підказки подання не налізають на рядок Issues/Discussion - між ними видимий проміжок (якщо підказки є).
    if (open.hintsBottom > 0) {
      const overlapsHorizontally = open.hintsRight > open.triggersLeft;
      if (overlapsHorizontally) expect(open.triggersTop - open.hintsBottom, 'підказки подання впритул до рядка Issues/Discussion').toBeGreaterThanOrEqual(4);
    }
  } finally {
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});

/**
 * ✎ doc-header-1366-3 (P-1208-HEADER-RESERVE, live b57c 08.12): документ з банером «Returned for edits» на 1366 - відкриття Issues /
 * Discussion / History не зсуває верх сітки й рядок дій (Validate · More · Submit) більш ніж на 4 px. Вимір - від закритого стану
 * тієї ж сторінки; банер із довгою причиною повернення (на вужчій робочій області він інакше переносився).
 */
test('doc-header-1366-3: a returned document keeps the grid and the action row still when Issues / Discussion / History open', async ({ page, browser }) => {
  await signIn(page);
  await page.setViewportSize({ width: 1366, height: 900 });
  const created = { roleId: 0, userId: 0 };
  try {
    const doc = await arranged(page, browser, created);
    // The sheet has a methodology: a month that was never calculated is not submitted (ECR-SUB-4221.neverCalculated).
    await recalculate(page, doc);
    const submitted = await submitWhenRecalcDone(page.request, doc.documentId, { sheetDefId: doc.sheetDefId, periodKey: doc.periodKey, acknowledgeWarnings: true });
    expect(submitted.status(), `submit: ${await submitted.text()}`).toBe(204);
    const reopened = await page.request.post(`/api/v1/documents/${String(doc.documentId)}/reopen`, {
      data: {
        sheetDefId: doc.sheetDefId,
        periodKey: doc.periodKey,
        reason: 'e2e doc-header-1366-3: row 1 does not match the acts, please check the units of measure, the fuel rate and the reporting period before sending the sheet again',
      },
    });
    expect(reopened.status(), `reopen: ${await reopened.text()}`).toBe(204);

    const url = `/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}`;
    const measure = (): Promise<{ grid: number; actions: number; banner: number; status: number }> =>
      page.evaluate(() => {
        const top = (selector: string): number => Math.round((document.querySelector(selector)?.getBoundingClientRect().top ?? -1) * 10) / 10;
        const height = (selector: string): number => Math.round((document.querySelector(selector)?.getBoundingClientRect().height ?? -1) * 10) / 10;

        return { grid: top('revo-grid'), actions: top('[data-testid="document-actions"]'), banner: height('[data-banner-kind="returned"]'), status: top('[data-testid="document-status"]') };
      });
    const triggers: { name: string; open: () => Promise<void> }[] = [
      { name: 'issues', open: () => page.locator('[data-inspector-triggers] >> role=button[name=/^Issues/]').first().click() },
      { name: 'discussion', open: () => page.locator('[data-discussion-trigger]').click() },
      { name: 'history', open: () => page.locator('[data-inspector-triggers] >> role=button[name=/^History/]').first().click() },
    ];
    const lines: string[] = [];
    let worst = 0;
    for (const trigger of triggers) {
      await page.goto(url);
      await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
      await expect(page.locator('[data-banner-kind="returned"]'), "банер повернення не з'явився").toBeVisible({ timeout: 30_000 });
      await page.waitForTimeout(1_500);
      const closed = await measure();
      await shot(page, `returned-${trigger.name}-closed`);
      await trigger.open();
      await page.waitForTimeout(1_500);
      const open = await measure();
      await shot(page, `returned-${trigger.name}-open`);
      const gridShift = Math.abs(open.grid - closed.grid);
      const actionsShift = Math.abs(open.actions - closed.actions);
      worst = Math.max(worst, gridShift, actionsShift);
      lines.push(`${trigger.name}: grid ${String(closed.grid)}->${String(open.grid)} (${String(gridShift)}px), actions ${String(closed.actions)}->${String(open.actions)} (${String(actionsShift)}px), banner h ${String(closed.banner)}->${String(open.banner)}`);
    }
    console.log(`doc-header-1366-3 shifts: ${lines.join(' | ')}`);
    expect(worst, `відкриття панелі зсунуло сітку або рядок дій: ${lines.join(' | ')}`).toBeLessThanOrEqual(4);
  } finally {
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});

/**
 * ✎ doc-header-1366-3 (Water Report, режим «на весь екран», людина 08.12): між панеллю таблиці й підказкою «Select a cell…» немає
 * порожньої смуги, а сітка на висоті 600-700 px вміщає щонайменше 10 рядків даних (висота сітки мінус шапка, ділена на рядок).
 */
test('doc-header-1366-3: full screen has no empty band over the hint and fits 10 data rows at 600-700 px', async ({ page, browser }) => {
  await signIn(page);
  const created = { roleId: 0, userId: 0 };
  try {
    const doc = await arranged(page, browser, created);
    const url = `/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}&full=1`;
    const lines: string[] = [];
    for (const [width, height] of [[1366, 600], [1366, 700], [1600, 650]] as const) {
      await page.setViewportSize({ width, height });
      await page.goto(url);
      await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
      await page.waitForTimeout(1_000);
      const m = await page.evaluate(() => {
        const box = (selector: string): DOMRect | undefined => document.querySelector(selector)?.getBoundingClientRect();
        const toolbar = box('.ecr-grid-toolbar');
        const hint = box('[data-formula-bar]');
        const grid = box('revo-grid');
        const header = box('revogr-header');
        const row = box('revogr-data[type="rgRow"] .rgRow');

        return {
          band: Math.round(((hint?.top ?? 0) - (toolbar?.bottom ?? 0)) * 10) / 10,
          capacity: Math.floor(((grid?.height ?? 0) - (header?.height ?? 0)) / Math.max(row?.height ?? 30, 1)),
        };
      });
      lines.push(`${String(width)}x${String(height)}: band ${String(m.band)}px, rows ${String(m.capacity)}`);
      await shot(page, `full-${String(width)}x${String(height)}`);
      expect(m.band, `порожня смуга над підказкою у full screen: ${lines.join(' | ')}`).toBeLessThanOrEqual(14);
      expect(m.capacity, `у full screen менше 10 рядків: ${lines.join(' | ')}`).toBeGreaterThanOrEqual(10);
    }
    console.log(`doc-header-1366-3 full screen: ${lines.join(' | ')}`);
  } finally {
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});

/**
 * ✎ doc-header-1366-4 (AC-3, live b59c 08.12): рядок стану й рядок дій - ОДИН рядок (верхи збігаються в межах 4 px) на 1366 і 1600 px
 * з Issues і з Discussion, а відкриття панелі зсуває верх сітки не більш ніж на 4 px (було 24 px на 1600 з Discussion).
 */
test('doc-header-1366-4: status and actions share one row at 1366 and 1600 and the grid stays put with Issues / Discussion', async ({ page, browser }) => {
  await signIn(page);
  const created = { roleId: 0, userId: 0 };
  try {
    const doc = await arranged(page, browser, created);
    const url = `/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}`;
    const measure = (): Promise<{ grid: number; statusTop: number; actionsTop: number; toolbar: number }> =>
      page.evaluate(() => {
        const top = (selector: string): number => Math.round((document.querySelector(selector)?.getBoundingClientRect().top ?? -1) * 10) / 10;

        return {
          grid: top('revo-grid'),
          statusTop: top('[data-testid="document-status"]'),
          actionsTop: top('[data-testid="document-actions"]'),
          toolbar: Math.round((document.querySelector('[data-testid="document-toolbar"]')?.getBoundingClientRect().height ?? -1) * 10) / 10,
        };
      });
    const lines: string[] = [];
    for (const width of [1366, 1600]) {
      await page.setViewportSize({ width, height: 900 });
      await page.goto(url);
      await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
      await page.waitForTimeout(1_500);
      const closed = await measure();
      for (const panel of ['issues', 'discussion']) {
        await page.goto(`${url}&panel=${panel}`);
        await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
        await page.waitForTimeout(1_500);
        const open = await measure();
        await shot(page, `status-row-${panel}`);
        lines.push(`${String(width)} ${panel}: grid ${String(closed.grid)}->${String(open.grid)}, status top ${String(open.statusTop)} actions top ${String(open.actionsTop)}, toolbar h ${String(open.toolbar)}`);
        expect(Math.abs(open.grid - closed.grid), `сітка зсунулась: ${lines.join(' | ')}`).toBeLessThanOrEqual(4);
        expect(Math.abs(open.statusTop - open.actionsTop), `стан і дії в різних рядках: ${lines.join(' | ')}`).toBeLessThanOrEqual(4);
      }
    }
    console.log(`doc-header-1366-4: ${lines.join(' | ')}`);
  } finally {
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});

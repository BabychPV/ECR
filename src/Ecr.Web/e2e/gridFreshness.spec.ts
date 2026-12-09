import { expect, test, type Browser, type Locator, type Page } from '@playwright/test';
import { signIn } from './multiSheet';
import { arrange, createEditor, Editor, editorContext, ok, recalculate, type Arranged, type IssuesResponse } from './missingInputsFixture';

/**
 * ✎ integ-fx-grid-freshness AC-0/AC-2/AC-4 (тестер full-1206 A-01, A-02, A-15): правка входу методології — і колонка методології
 * в сітці показує НОВЕ значення сама, без F5, щойно перерахунок закінчився; червона «!» шапки й Issues кажуть те саме;
 * клавіатура сітки (Ctrl+Home) веде в межах сітки, не прокручуючи сторінку; Enter після вводу закриває редактор.
 *
 * Тестер: 3 рядки Gas, Qty 4, Factor 2 → 5; «✓ Calculated», Mass 20, а Emission 24 замість 60 до F5 (сітка перечитувала зрізи
 * лише по кінці задачі формул, посеред розрахунку). Тут той самий шлях на фікстурі `missingInputsFixture.ts`: OUT = @A * 2
 * (методологія), рядок 1 A = 4 → 5 (OUT 8 → 10), рядок 2 без A → 3 (OUT 6, проблема MissingInputs зникає).
 * Запуск: workflow `e2e-stand` з `grep: gridFreshness`.
 * ⛔ Без стенда файл ПАДАЄ (вхід/запити до API), а не пропускається (honesty-guard).
 */
test.describe.configure({ timeout: 420_000 });

const cellAt = (page: Page, col: number, row: number) =>
  page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="${String(col)}"][data-rgrow="${String(row)}"]`);
const number = (value: number): RegExp => new RegExp(`(^|[^\\d.])${String(value)}(\\.0+)?([^\\d.]|$)`);

test('grid-freshness: the methodology column, the header dot and Issues refresh after recalculation without F5; Ctrl+Home stays in the grid', async ({
  page,
  browser,
}) => {
  await signIn(page);
  await page.setViewportSize({ width: 1440, height: 900 });
  const created = { roleId: 0, userId: 0 };
  try {
    await runScenario(page, browser, created);
  } finally {
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});

async function runScenario(page: Page, browser: Browser, created: { roleId: number; userId: number }): Promise<void> {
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
  // ⚠ Автоперерахунок після правки бачить нову прив'язку щонайпізніше через `BoundTablesCache.Lifetime` (60 с).
  const boundAt = Date.now();
  await recalculate(page, arranged);

  const query = `periodKey=${String(arranged.periodKey)}`;
  const documentUrl = `/api/v1/documents/${String(arranged.documentId)}`;
  const serverIssues = async (): Promise<number> =>
    (await ok<IssuesResponse>(await page.request.get(`${documentUrl}/calculation-issues?${query}`), 'проблеми розрахунку')).items.length;
  await expect.poll(serverIssues, { timeout: 60_000, message: 'сервер не записав проблему MissingInputs' }).toBe(1);
  const calculatedAt = async (): Promise<string> => {
    const status = await ok<{ calculatedAt: string | null; resultsStale: boolean | null; activeJobs: unknown[] }>(
      await page.request.get(`${documentUrl}/calc-status?${query}`),
      'стан розрахунку',
    );
    return status.activeJobs.length === 0 && status.resultsStale === false ? (status.calculatedAt ?? '') : 'busy';
  };
  await page.waitForTimeout(Math.max(0, 65_000 - (Date.now() - boundAt)));

  await page.goto(`/documents/${String(arranged.documentId)}?${query}`);
  const out = cellAt(page, 2, 0);
  await expect(out).toHaveText(number(8), { timeout: 60_000 });
  await expect.poll(calculatedAt, { timeout: 60_000, message: 'перерахунок фікстури не закінчився' }).not.toBe('busy');
  const before = await calculatedAt();

  // AC-4: курсор на іншій комірці (KIND рядка 2) — Ctrl+Home веде на першу комірку сітки, сторінка стоїть.
  await cellAt(page, 1, 1).click();
  await page.waitForTimeout(300);
  const scrollBefore = await page.evaluate(() => window.scrollY);
  await page.keyboard.press('Control+Home');
  await page.waitForTimeout(300);
  expect(await page.evaluate(() => window.scrollY), 'Ctrl+Home прокрутив сторінку').toBe(scrollBefore);
  await page.keyboard.type('5');
  await page.keyboard.press('Enter');
  // AC-4: Enter фіксує й закриває редактор (без кліку деінде).
  await expect(page.locator('revo-grid .edit-input-wrapper'), 'редактор лишився відкритим після Enter').toHaveCount(0, { timeout: 3_000 });
  await expect(cellAt(page, 0, 0), 'Ctrl+Home не перевів курсор на першу комірку').toHaveText('5', { timeout: 10_000 });

  await expect
    .poll(async () => {
      const at = await calculatedAt();
      return at !== 'busy' && at !== before;
    }, { timeout: 150_000, intervals: [1_000], message: 'автоперерахунок правки не завершився' })
    .toBe(true);
  // AC-0/AC-1: ≤ 5 с після кінця перерахунку — нове значення методології в сітці, без F5.
  await expect(out, 'колонка методології лишилась старою після перерахунку (A-01)').toHaveText(number(10), { timeout: 5_000 });

  // AC-2: заповнити A рядка 2 — проблема зникає, і шапка («!»), і Issues кажуть одне й те саме.
  await cellAt(page, 0, 1).click();
  await page.waitForTimeout(300);
  await page.keyboard.type('3');
  await page.keyboard.press('Enter');
  await expect(page.locator('revo-grid .edit-input-wrapper'), 'редактор лишився відкритим після Enter').toHaveCount(0, { timeout: 3_000 });
  await expect(cellAt(page, 0, 1)).toHaveText('3', { timeout: 10_000 });
  await expect
    .poll(serverIssues, { timeout: 150_000, intervals: [500], message: 'автоперерахунок не прибрав проблему на сервері' })
    .toBe(0);
  await expect(cellAt(page, 2, 1), 'OUT рядка 2 не оновився без F5').toHaveText(number(6), { timeout: 5_000 });
  const issuesButton = page.locator('[data-inspector-issues]').first();
  await expect(issuesButton).toHaveAttribute('data-inspector-issues', /^(0|none)$/, { timeout: 5_000 });
  await expect(page.getByTestId('sheet-fill-error-dot'), 'шапка «!» при Issues «No issues» (A-02)').toHaveCount(0, { timeout: 5_000 });

  await typingDuringRefetch(page, arranged, cellAt(page, 0, 0));
}

/**
 * ✎ integ-fx-grid-requests AC-3/AC-4 (огляд fx-grid-freshness): доказ на РЕАЛЬНІЙ сітці, а не на моделі редактора. Перечитування
 * зрізу (кнопка «Refresh») зупинено в дорозі; людина вводить «100» по 60 мс/символ, відповідь зрізу приходить між другим і
 * третім символом. Збережено має бути 100 (а не 10), а після Enter комірка ні на мить не повертається до старого «5».
 */
async function typingDuringRefetch(page: Page, arranged: Arranged, target: Locator): Promise<void> {
  // ✎ perf-doc93: зріз читається через `…/compact`.
  const sliceGet = new RegExp(`/api/v1/documents/${String(arranged.documentId)}/tables/\\d+(/compact)?(\\?|$)`);
  let release: () => void = () => undefined;
  const held = new Promise<void>((resolve) => {
    release = resolve;
  });
  let heldRequests = 0;
  await page.route(sliceGet, async (route) => {
    if (route.request().method() !== 'GET') return route.continue();
    heldRequests += 1;
    await held;
    return route.continue();
  });
  try {
    await page.getByTestId('sheet-refresh').click();
    await expect.poll(() => heldRequests, { timeout: 10_000, message: 'перечитування зрізу не почалося' }).toBeGreaterThan(0);
    await target.click();
    await page.waitForTimeout(300);
    await page.keyboard.type('1', { delay: 60 });
    await page.keyboard.type('0', { delay: 60 });
    release();
    await page.keyboard.type('0', { delay: 60 });
    await page.evaluate(() => {
      const cell = document.querySelector('revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="0"][data-rgrow="0"]');
      const seen: string[] = [];
      (window as unknown as { __cellHistory: string[] }).__cellHistory = seen;
      if (cell !== null) new MutationObserver(() => seen.push((cell.textContent ?? '').trim())).observe(cell, { childList: true, subtree: true, characterData: true });
    });
    await page.keyboard.press('Enter');
    await expect(page.locator('revo-grid .edit-input-wrapper'), 'редактор лишився відкритим після Enter').toHaveCount(0, { timeout: 3_000 });
    await expect(target, '«100» збережено як «10» (A-03): перечитування зрізу посеред вводу з\'їло символ').toHaveText('100', { timeout: 10_000 });
    await page.waitForTimeout(1_500);
    const history = await page.evaluate(() => (window as unknown as { __cellHistory: string[] }).__cellHistory);
    const firstNew = history.indexOf('100');
    expect(history.slice(Math.max(firstNew, 0)), `комірка «миготіла» назад до старого після коміту: ${history.join(' → ')}`).not.toContain('5');
  } finally {
    release();
    await page.unroute(sliceGet);
  }
}

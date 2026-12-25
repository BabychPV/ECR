import { expect, test, type Browser, type Page } from '@playwright/test';
import { signIn } from './multiSheet';
import { arrange, createEditor, Editor, editorContext, ok, recalculate, type Arranged, type IssuesResponse } from './missingInputsFixture';

/**
 * ✎ integ-issues-stale-header AC-0/AC-2 (маршрут тестера `issues-fresh`, b48 06.12): користувач заповнює комірку, на яку
 * вказувала проблема розрахунку; автоперерахунок після правки проходить — і шапка («Calculated with issues»), кнопка Issues
 * («1 issue») та інспектор («Fill in …», «Recalculating… issues will update») оновлюються САМІ, без F5; «Validate» після правки
 * показує те саме.
 *
 * До фіксу: друга правка після завершеного прогону не будила `calc-status` (рішення за карткою, що лишилась `resultsStale:
 * true`), опитування стояло, задача правки проходила непомітно — усе лишалось старим до F5.
 *
 * Фікстура — `missingInputsFixture.ts` (рядок 2 «Gas» без обов'язкового входу A → проблема MissingInputs).
 * Запуск: `tools/e2e-stand.ps1 -Grep issuesFresh` або workflow `e2e-stand` з `grep: issuesFresh`.
 * ⛔ Без стенда файл ПАДАЄ (вхід/запити до API), а не пропускається (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });

const cellAt = (page: Page, col: number, row: number) =>
  page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="${String(col)}"][data-rgrow="${String(row)}"]`);

/** The chip of the header while it says «Calculated with issues». */
const calculatedWithIssues = (page: Page) => page.locator('[data-testid="calc-status"][data-calc-issues="true"]');

test('issues-fresh: filling the cell an issue pointed at clears the header, Issues and the inspector without F5; Validate agrees', async ({ page, browser }) => {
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
  // ⚠ Автоперерахунок після правки бачить нову прив'язку методології щонайпізніше через `BoundTablesCache.Lifetime` (60 с):
  // раніше правка лишає лише «Results out of date» (перший прогін CI 47679218340 саме так і впав).
  const boundAt = Date.now();
  await recalculate(page, arranged);

  const issuesUrl = `/api/v1/documents/${String(arranged.documentId)}/calculation-issues?periodKey=${String(arranged.periodKey)}`;
  const serverIssues = async (): Promise<number> =>
    (await ok<IssuesResponse>(await page.request.get(issuesUrl), 'проблеми розрахунку')).items.length;
  await expect.poll(serverIssues, { timeout: 60_000, message: 'сервер не записав проблему MissingInputs' }).toBe(1);

  // 1. Проблема видна: кнопка Issues «1», чип «Calculated with issues».
  await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.periodKey)}`);
  const issuesButton = page.locator('[data-inspector-issues]').first();
  await expect(issuesButton).toHaveAttribute('data-inspector-issues', '1', { timeout: 60_000 });
  await expect(page.getByTestId('calc-status')).toHaveAttribute('data-calc-issues', 'true', { timeout: 30_000 });

  // 2. Як у тестера: спершу інша правка і її автоперерахунок до кінця (картка в кеші вкладки лишається «застаріло»), лише
  //    потім — виправлення. Перша правка після відкриття дефекту не показує: її будила картка.
  const statusUrl = `/api/v1/documents/${String(arranged.documentId)}/calc-status?periodKey=${String(arranged.periodKey)}`;
  const calculatedAt = async (): Promise<string> => {
    const status = await ok<{ calculatedAt: string | null; resultsStale: boolean | null; activeJobs: unknown[] }>(
      await page.request.get(statusUrl),
      'стан розрахунку',
    );
    return status.activeJobs.length === 0 && status.resultsStale === false ? (status.calculatedAt ?? '') : 'busy';
  };
  await page.waitForTimeout(Math.max(0, 65_000 - (Date.now() - boundAt)));
  const before = await calculatedAt();
  const first = cellAt(page, 0, 0);
  await expect(first).toBeVisible({ timeout: 30_000 });
  await first.click();
  await page.waitForTimeout(300);
  await page.keyboard.type('5');
  await page.keyboard.press('Enter');
  await expect(first).toHaveText('5', { timeout: 10_000 });
  await expect
    .poll(async () => {
      const at = await calculatedAt();
      return at !== 'busy' && at !== before;
    }, { timeout: 150_000, intervals: [1_000], message: 'автоперерахунок першої правки не завершився' })
    .toBe(true);
  await expect(page.getByTestId('calc-status')).toHaveAttribute('data-calc-status', 'upToDate', { timeout: 30_000 });
  await expect(issuesButton).toHaveAttribute('data-inspector-issues', '1');

  // 3. Заповнити A рядка 2 (на нього вказує проблема) — як людина, у сітці.
  const cell = cellAt(page, 0, 1);
  await expect(cell).toBeVisible({ timeout: 30_000 });
  // Прогін 47685381603: редактор лишався відкритим із «3» після Enter — фіксуємо ще й переходом на іншу комірку (як людина мишею).
  await cell.click();
  await page.waitForTimeout(300);
  await page.keyboard.type('3');
  await page.keyboard.press('Enter');
  await page.waitForTimeout(500);
  if ((await page.locator('revo-grid input, revo-grid textarea').count()) > 0) await cellAt(page, 1, 0).click();
  await expect(cell).toHaveText('3', { timeout: 10_000 });

  // 4. Автоперерахунок після правки (сервер, з відкладенням) — кінець фіксується правдою сервера.
  await expect
    .poll(serverIssues, { timeout: 150_000, intervals: [500], message: 'автоперерахунок після правки не прибрав проблему на сервері' })
    .toBe(0);

  // AC-0: ≤ 5 с після кінця перерахунку — кнопка Issues «0», чип без «with issues», без F5.
  await expect(issuesButton, 'Issues не оновився сам після перерахунку').toHaveAttribute('data-inspector-issues', /^(0|none)$/, { timeout: 5_000 });
  // With nothing wrong the header has no chip at all, so its absence is as good as a chip without the mark.
  await expect(calculatedWithIssues(page), 'шапка лишилась «Calculated with issues»').toHaveCount(0, { timeout: 5_000 });

  // Інспектор: ні «Fill in …», ні вічного «Recalculating… issues will update».
  await issuesButton.click();
  await expect(page.locator('[data-issues-calc-state]'), '«Recalculating… issues will update» не зник').toHaveCount(0, { timeout: 10_000 });
  await expect(page.getByText(/Fill in:/)).toHaveCount(0);

  // AC-2: «Validate» після правки — той самий стан, що Issues (жодної проблеми).
  await page.getByRole('button', { name: 'Validate', exact: true }).first().click();
  await expect(issuesButton).toHaveAttribute('data-inspector-issues', '0', { timeout: 15_000 });
  await expect(issuesButton).toContainText('No issues');
}

/**
 * ✎ integ-issues-stale-header-2 AC-0/AC-2 (тестер b57c 08.12, маршрут `issues-fresh` — 4-й прогін поспіль «не зникає сама»):
 * НОВИЙ документ (ще жодного прогону, як у тестера), час — ВІД ПРАВКИ (бюджет тестера — 20 с), а не від кінця перерахунку.
 *
 * Чому тест вище зелений, а live — ні (траса на копії репетиції 08.12, 84bfd3dea):
 * 1. він спершу чекав правди сервера до 150 с (`expect.poll(serverIssues…)`) і лише потім міряв «≤ 5 с після кінця
 *    перерахунку»; автоперерахунок після правки стартував через `CalculationTrigger.EditDebounce` = 20 с — це вікно лежало
 *    ПОЗА виміром (Factor → «No issues» за 21,7 с, клієнт — за 0,5 с після кінця прогону);
 * 2. його документ уже рахувався (`recalculate`), а в документі без жодного прогону (`calculatedAt = null`) чип після
 *    збереження не чекає задачі (`calcStatusPollMs`): єдиний запит `calc-status` після PATCH ішов до постановки, і з коротшим
 *    вікном прогін проходив непомітно — проблема з'являлась лише після НАСТУПНОЇ правки.
 *
 * Бюджет 20 с (бюджет тестера; огляд PR #1070: запас на завантажених шардах; 20 с debounce дає ~22,7 с — усе ще червоне) від правки: формули правки (~1–2 с) + вікно злиття + прогін + опитування `calc-status` (3 с). До фіксу —
 * щонайменше 20 с вікна + решта, тобто червоний завжди.
 */
const FromEditBudgetMs = 20_000;

/**
 * ✎ fx-calc-issues-ui-1213 AC-3 (тестер b67: поява 7,5 с; рішення людини 13.12): поява проблеми ≤ 5 с від збереження правки —
 * вікно злиття сервера 1,5 с (`CalculationTrigger.EditDebounce`) + опитування `calc-status` щосекунди, поки задача очікується
 * чи йде (`CalcStatusActivePollMs`). Виміряне число пишеться в анотацію `appear-after-edit-ms` і в лог прогону.
 */
const AppearBudgetMs = 5_000;

test('issues-fresh (tester route): on a new document the issue shows ≤ 20 s after the edit and clears ≤ 20 s after the fix — no Validate, no F5', async ({ page, browser }) => {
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
    // Автоперерахунок після правки бачить нову прив'язку щонайпізніше через `BoundTablesCache.Lifetime` (60 с). Перерахунку
    // вручну НЕМАЄ: документ, як у тестера, ще жодного разу не рахувався.
    await page.waitForTimeout(65_000);
    const statusUrl = `/api/v1/documents/${String(arranged.documentId)}/calc-status?periodKey=${String(arranged.periodKey)}`;
    const status = await ok<{ calculatedAt: string | null }>(await page.request.get(statusUrl), 'стан розрахунку');
    expect(status.calculatedAt, 'документ мав лишитись без жодного прогону').toBeNull();

    await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.periodKey)}`);
    const issuesButton = page.locator('[data-inspector-issues]').first();
    await expect(issuesButton).toBeVisible({ timeout: 60_000 });
    await expect(issuesButton).not.toHaveAttribute('data-inspector-issues', '1');

    // AC-2: правка рядка 1 (A: 4 → 5) будить автоперерахунок — проблема рядка 2 («Gas» без A) з'являється сама ≤ бюджету
    // (тестер: 21 с до «1 issue»).
    const first = cellAt(page, 0, 0);
    await expect(first).toBeVisible({ timeout: 30_000 });
    await first.click();
    await page.waitForTimeout(300);
    const editSaved = page.waitForResponse((r) => r.request().method() === 'PATCH' && r.url().includes('/cells') && r.ok());
    await page.keyboard.type('5');
    await page.keyboard.press('Enter');
    await editSaved;
    const editedAt = Date.now();
    await expect(issuesButton, `проблема не з'явилась за ${String(AppearBudgetMs / 1000)} с після правки`).toHaveAttribute(
      'data-inspector-issues',
      '1',
      { timeout: AppearBudgetMs },
    );
    const appearedMs = Date.now() - editedAt;
    console.info(`[замір] issues-fresh: проблема з'явилась через ${String(appearedMs)} мс після збереження правки (бюджет ${String(AppearBudgetMs)} мс)`);
    test.info().annotations.push({ type: 'appear-after-edit-ms', description: String(appearedMs) });
    expect(appearedMs, 'поява проблеми після правки — не довше 5 с').toBeLessThanOrEqual(AppearBudgetMs);

    // AC-0: ввести A рядка 2 (на нього вказує «Fill in») — від збереження до «No issues» ≤ бюджету, без Validate і F5.
    const cell = cellAt(page, 0, 1);
    await cell.click();
    await page.waitForTimeout(300);
    const fixSaved = page.waitForResponse((r) => r.request().method() === 'PATCH' && r.url().includes('/cells') && r.ok());
    await page.keyboard.type('3');
    await page.keyboard.press('Enter');
    await fixSaved;
    const fixedAt = Date.now();
    await expect(issuesButton, `Issues не очистився сам за ${String(FromEditBudgetMs / 1000)} с після правки`).toHaveAttribute(
      'data-inspector-issues',
      /^(0|none)$/,
      { timeout: FromEditBudgetMs },
    );
    await expect(calculatedWithIssues(page)).toHaveCount(0, { timeout: 5_000 });
    test.info().annotations.push({ type: 'clear-after-edit-ms', description: String(Date.now() - fixedAt) });
  } finally {
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});
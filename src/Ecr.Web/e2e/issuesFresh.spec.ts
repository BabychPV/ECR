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

  // 3. Заповнити A рядка 2 (на нього вказує проблема) — як людина, у сітці. ⚠ Прогін CI 47683833239: після перерахунку сітка
  // перечитує зріз і перемальовує рядки — перший клік міг піти в комірку, що зникала; повтор лише поки значення не з'явилось.
  const cell = cellAt(page, 0, 1);
  await expect(cell).toBeVisible({ timeout: 30_000 });
  await expect(async () => {
    await page.keyboard.press('Escape');
    await cell.click();
    await page.waitForTimeout(300);
    await page.keyboard.type('3');
    await page.keyboard.press('Enter');
    await expect(cell).toHaveText('3', { timeout: 3_000 });
  }).toPass({ timeout: 30_000 });

  // 4. Автоперерахунок після правки (сервер, з відкладенням) — кінець фіксується правдою сервера.
  await expect
    .poll(serverIssues, { timeout: 150_000, intervals: [500], message: 'автоперерахунок після правки не прибрав проблему на сервері' })
    .toBe(0);

  // AC-0: ≤ 5 с після кінця перерахунку — кнопка Issues «0», чип без «with issues», без F5.
  await expect(issuesButton, 'Issues не оновився сам після перерахунку').toHaveAttribute('data-inspector-issues', /^(0|none)$/, { timeout: 5_000 });
  await expect(page.getByTestId('calc-status'), 'шапка лишилась «Calculated with issues»').not.toHaveAttribute('data-calc-issues', 'true', {
    timeout: 5_000,
  });

  // Інспектор: ні «Fill in …», ні вічного «Recalculating… issues will update».
  await issuesButton.click();
  await expect(page.locator('[data-issues-calc-state]'), '«Recalculating… issues will update» не зник').toHaveCount(0, { timeout: 10_000 });
  await expect(page.getByText(/Fill in:/)).toHaveCount(0);

  // AC-2: «Validate» після правки — той самий стан, що Issues (жодної проблеми).
  await page.getByRole('button', { name: 'Validate', exact: true }).first().click();
  await expect(issuesButton).toHaveAttribute('data-inspector-issues', '0', { timeout: 15_000 });
  await expect(issuesButton).toContainText('No issues');
}

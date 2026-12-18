import { expect, test, type Browser, type Page } from '@playwright/test';
import { signIn } from './multiSheet';
import { revealCalcPanels } from './notices';
import { arrange, createEditor, Editor, editorContext, ok, recalculate, TableCalc, type Arranged, type IssuesResponse } from './missingInputsFixture';

/**
 * AN-164/AN-180 на живому стенді (`tools/e2e-stand.ps1`, workflow `e2e-stand`, `-Grep "AN-180"`): рядок, який правило
 * методології ЗАКРИЛО, але формулі бракує входу (порожня колонка `A`), раніше давав тихий нуль — 0 результатів, 0
 * невдалих кроків, 0 проблем (живий doc 96, LTD-A41). Тепер після перерахунку:
 *   (а) сервер віддає проблему `MissingInputs` з правилом, що закрило рядок, і колонкою, яку треба заповнити;
 *   (б) банер над сіткою — окрема група «… — 1 row: input data missing», підказка «формулам бракує вихідних даних»,
 *       рядок «Row 2 · rule row.KIND == "Gas": fill «A»»; клік відкриває таблицю й підсвічує комірку рядка.
 *
 * Фікстура — повністю через публічний API (прийом `calculationIssues.spec.ts`): шаблон з аркушем S1 і таблицею TCALC
 * (A Decimal, KIND String, OUT Calculated) -> проєкт -> документ -> два рядки «Gas» (A = 4 і A порожня) -> методологія з
 * правилом `{KIND: "Gas"}`, формулою `@A * 2`, золотим тестом і прив'язкою до OUT -> публікація -> перерахунок.
 *
 * ⚠ Дані одноразові: методологію й версію після публікації API не видаляє.
 * ⛔ Без стенда файл ПАДАЄ (вхід/запити до API), а не пропускається (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });

test('AN-180 missing inputs (бракує входів формул): a matched row without formula inputs shows the «input data missing» group with the column and jumps to the cell', async ({ page, browser }) => {
  await signIn(page);
  await page.setViewportSize({ width: 1440, height: 900 });
  const created = { roleId: 0, userId: 0 };
  try {
    await runScenario(page, browser, created);
  } finally {
    // Користувач лишається без ролей (видалити його API не дає); роль видаляється ПІСЛЯ зняття (інакше 409).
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
  await recalculate(page, arranged);

  // 1. Сервер: рівно одна проблема — рядок № 2 без A, вид MissingInputs, правило-умова row.KIND == "Gas", колонка A.
  const issuesUrl = `/api/v1/documents/${String(arranged.documentId)}/calculation-issues?periodKey=${String(arranged.periodKey)}`;
  await expect
    .poll(async () => (await ok<IssuesResponse>(await page.request.get(issuesUrl), 'проблеми розрахунку')).items.length, {
      timeout: 60_000,
      message: 'сервер не записав проблему MissingInputs після перерахунку (тихий нуль)',
    })
    .toBe(1);
  const issues = await ok<IssuesResponse>(await page.request.get(issuesUrl), 'проблеми розрахунку');
  expect(issues.items[0]).toMatchObject({
    tableCode: TableCalc,
    rowNumber: 2,
    rowKey: arranged.emptyRowKey,
    kind: 'MissingInputs',
    methodologyCode: arranged.methodologyCode,
    ruleCode: 'row.KIND == "Gas"',
  });
  expect((issues.items[0]?.columns ?? []).map((c) => c.code)).toEqual(['A']);
  // AN-164b: колонка таблиці приходить ІЗ заголовком (порожній заголовок означає «вхід поза колонками» — інший підпис).
  expect(issues.items[0]?.columns?.[0]?.nameL10n?.values?.en).toBe('A');

  // 2. Клієнт: банер (згорнутий за замовчуванням — пам'ять згортання чиста) → розгорнути.
  await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.periodKey)}`);
  await page.evaluate(() => {
    try {
      for (const key of Object.keys(window.localStorage)) {
        if (key.startsWith('ecr.unmatchedRows.collapsed')) window.localStorage.removeItem(key);
      }
    } catch {
      // Сховище недоступне — банер однаково згорнутий за замовчуванням.
    }
  });
  await page.reload();
  // ✎ B78: одна панель «Проблеми розрахунку» — причина «немає входних даних» рядком з бейджем; перелік — у деталях.
  await revealCalcPanels(page);
  const panel = page.getByTestId('document-calc-issues');
  await expect(panel).toBeVisible({ timeout: 60_000 });
  const cause = page.getByTestId('document-calc-issue');
  await expect(cause).toHaveCount(1);
  await expect(cause).toHaveAttribute('data-kind', 'missingInputs');
  await expect(page.getByTestId('document-calc-issue-title')).toContainText('1 row not calculated: input data are missing');
  const toggle = page.getByTestId('document-calc-issues-details-toggle');
  await toggle.click();
  await expect(toggle).toHaveAttribute('aria-expanded', 'true');

  const banner = page.getByTestId('document-unmatched-rows');
  const group = banner.getByTestId('document-unmatched-rows-group');
  await expect(group).toHaveCount(1);
  await expect(group).toContainText('Sheet 1 · Calculated table — 1 row: input data missing');
  await expect(page.getByTestId('document-missing-input-rows-hint')).toContainText('the formulas lack input data');
  // Підказки «без правила» і «категорію не визначено» тут неправдиві — їх немає.
  await expect(page.getByTestId('document-unmatched-rows-hint')).toHaveCount(0);
  await expect(page.getByTestId('document-rejected-rows-hint')).toHaveCount(0);

  // 3. Рядок — правило й колонка до заповнення; клік відкриває таблицю й підсвічує комірку рядка.
  const link = group.getByTestId('document-rejected-row-link');
  await expect(link).toHaveText('Row 2 · rule row.KIND == "Gas": fill «A»');
  await expect(link).toHaveAttribute('data-row-key', arranged.emptyRowKey);
  await link.click();
  const calcItem = page.locator(`[role="treeitem"][data-tree-table]`, { hasText: 'Calculated table' });
  await expect(calcItem).toHaveAttribute('aria-selected', 'true', { timeout: 30_000 });
  await expect(page.locator('.ecr-cell-nav-target'), 'підсвічена комірка рядка').toHaveCount(1, { timeout: 30_000 });
}

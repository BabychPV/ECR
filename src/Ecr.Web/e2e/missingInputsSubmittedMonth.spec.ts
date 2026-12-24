import { expect, test, type Page } from '@playwright/test';
import { submitWhenRecalcDone } from './calcIdle';
import { signIn } from './multiSheet';
import { openIssuesPanel, revealCalcPanels } from './notices';
import {
  arrange,
  createEditor,
  Editor,
  editorContext,
  ok,
  recalculate,
  TableCalc,
  type Arranged,
  type IssuesResponse,
} from './missingInputsFixture';

/**
 * B30 AC-1 (борг `integ-required-inputs-server` AC-0) на живому стенді (`tools/e2e-stand.ps1`, workflow `e2e-stand`,
 * `-Grep "B30 submitted month"`): документ із МІСЯЧНИМ шаблоном (`PerPeriodInstance` у місячному проєкті — форма HSE400, не
 * річна розкладка Land). Рядок із порожнім обов'язковим входом формули дає проблему `MissingInputs` (Warn) — але лише
 * поки місяць у чернетці:
 *   (а) чернетка: сервер віддає проблему, а панель «Проблеми розрахунку» показує групу «input data missing»;
 *   (б) місяць ПОДАНО: сервер не віддає `MissingInputs` (фільтр читання проблем, b087622b3), панелі й позначки немає;
 *   (в) Reopen у чернетку: проблема й панель повертаються.
 *
 * Фікстура — спільна з `calculationMissingInputs.spec.ts` (`missingInputsFixture.ts`): шаблон -> проєкт -> документ -> два
 * рядки «Gas» (A = 4 і A порожня) -> методологія з правилом -> публікація -> перерахунок.
 *
 * ⚠ Дані одноразові; наприкінці місяць повертається в чернетку (базова лінія — Draft), роль методолога знімається.
 * ⛔ Без стенда файл ПАДАЄ (вхід/запити до API), а не пропускається (honesty-guard).
 */
test.describe.configure({ timeout: 360_000 });

async function issuesOf(page: Page, arranged: Arranged): Promise<IssuesResponse['items']> {
  const url = `/api/v1/documents/${String(arranged.documentId)}/calculation-issues?periodKey=${String(arranged.periodKey)}`;
  const response = await ok<IssuesResponse>(await page.request.get(url), 'проблеми розрахунку');

  return response.items.filter((item) => item.kind === 'MissingInputs');
}

test('B30 submitted month: a monthly-template document drops the missing-input issue once the month is submitted and gets it back after Reopen', async ({ page, browser }) => {
  await signIn(page);
  await page.setViewportSize({ width: 1440, height: 900 });
  const created = { roleId: 0, userId: 0 };
  let arranged: Arranged | null = null;
  const state = { submitted: false };
  try {
    const ids = await createEditor(page, browser);
    created.roleId = ids.roleId;
    created.userId = ids.userId;
    const editor = await editorContext(browser, Editor.password);
    try {
      arranged = await arrange(page, editor.request);
    } finally {
      await editor.close();
    }
    await recalculate(page, arranged);
    await runScenario(page, arranged, state);
  } finally {
    // Базова лінія стенда: місяць у чернетці (409 — уже не Submitted: теж база); користувач — без ролей, роль видаляється ПІСЛЯ.
    // Лише якщо місяць досі подано: після (в) він уже в чернетці, а Reopen не-поданого сервер відхиляє (403).
    if (arranged !== null && state.submitted) {
      const back = await page.request.post(`/api/v1/documents/${String(arranged.documentId)}/reopen`, {
        data: { sheetDefId: arranged.sheetDefId, periodKey: arranged.periodKey, reason: 'e2e: B30, повернення базової лінії' },
      });
      expect([204, 409, 422], `reopen (cleanup): ${String(back.status())}`).toContain(back.status());
    }
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});

async function runScenario(page: Page, arranged: Arranged, state: { submitted: boolean }): Promise<void> {
  expect(arranged.sheetDefId, 'аркуш документа').toBeGreaterThan(0);
  const documentUrl = `/documents/${String(arranged.documentId)}?periodKey=${String(arranged.periodKey)}`;

  // (а) Чернетка: проблема є на сервері й у панелі.
  await expect
    .poll(async () => (await issuesOf(page, arranged)).length, {
      timeout: 60_000,
      message: 'сервер не записав проблему MissingInputs після перерахунку (тихий нуль)',
    })
    .toBe(1);
  expect((await issuesOf(page, arranged))[0]).toMatchObject({ tableCode: TableCalc, rowNumber: 2, kind: 'MissingInputs', ruleCode: 'row.KIND == "Gas"' });
  await page.goto(documentUrl);
  await revealCalcPanels(page);
  await expect(page.locator('[data-testid="document-calc-issue"][data-kind="missingInputs"]')).toHaveCount(1, { timeout: 60_000 });

  // (б) Подання місяця: сервер не віддає MissingInputs; панелі проблем немає. Попередження підтверджено (acknowledgeWarnings).
  const submit = await submitWhenRecalcDone(page.request, arranged.documentId, { sheetDefId: arranged.sheetDefId, periodKey: arranged.periodKey, acknowledgeWarnings: true });
  expect(submit.status(), `submit: ${String(submit.status())} ${await submit.text()}`).toBe(204);
  state.submitted = true;
  expect(await issuesOf(page, arranged), 'у поданого місяця немає MissingInputs («Required» не показується)').toHaveLength(0);
  await page.goto(documentUrl);
  // ⛔ Панель відкрита й завантажена (порожній стан), лише потім нуль: revealCalcPanels чекає пункт і тут не годиться.
  const aside = await openIssuesPanel(page);
  await expect(aside.locator('[data-issues-empty]')).toBeVisible();
  await expect(aside.locator('[data-issue-kind="calc"]')).toHaveCount(0);
  await expect(page.locator('[data-testid="document-calc-issue"][data-kind="missingInputs"]')).toHaveCount(0);
  await expect(page.getByTestId('document-unmatched-rows-group')).toHaveCount(0);

  // (в) Reopen у чернетку: проблема повертається.
  const reopen = await page.request.post(`/api/v1/documents/${String(arranged.documentId)}/reopen`, {
    data: { sheetDefId: arranged.sheetDefId, periodKey: arranged.periodKey, reason: 'e2e: B30, повернення в чернетку' },
  });
  expect(reopen.status(), `reopen: ${String(reopen.status())} ${await reopen.text()}`).toBe(204);
  state.submitted = false;
  await expect.poll(async () => (await issuesOf(page, arranged)).length, { timeout: 60_000, message: 'після Reopen MissingInputs не повернувся' }).toBe(1);
  await page.goto(documentUrl);
  await revealCalcPanels(page);
  await expect(page.locator('[data-testid="document-calc-issue"][data-kind="missingInputs"]')).toHaveCount(1, { timeout: 60_000 });
}

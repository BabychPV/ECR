import { mkdirSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { signIn } from './multiSheet';
import { arrange, createEditor, Editor, editorContext, type Arranged } from './missingInputsFixture';

/**
 * ✎ integ-fx-doc-workflow-ux AC-2/AC-5 (тестер full-1206 A-07, A-10): нечислове в числовій комірці відхиляється на клієнті
 * (правка не застосовується, PATCH не йде, є пояснення), нормальне число зберігається; знімки сторінки документа 1366/1600.
 * Запуск: workflow `e2e-stand` з `grep: docWorkflowUx`. Знімки — у `DOCWF_SHOTS` (локально), інакше не пишуться.
 * ⛔ Без стенда файл ПАДАЄ (вхід/запити до API), а не пропускається (honesty-guard).
 */
test.describe.configure({ timeout: 300_000 });

const cellAt = (page: Page, col: number, row: number) =>
  page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="${String(col)}"][data-rgrow="${String(row)}"]`);

/** Англійська назва місяця ключа періоду `yyyymm` (UI стенда — en). */
const monthName = (periodKey: number): string =>
  new Date(Date.UTC(Math.trunc(periodKey / 100), (periodKey % 100) - 1, 1)).toLocaleString('en-US', { month: 'long', timeZone: 'UTC' });

async function shot(page: Page, name: string): Promise<void> {
  const dir = process.env['DOCWF_SHOTS'];
  if (dir === undefined || dir.length === 0) return;
  mkdirSync(dir, { recursive: true });
  for (const width of [1366, 1600]) {
    await page.setViewportSize({ width, height: 900 });
    await page.waitForTimeout(400);
    await page.screenshot({ path: path.join(dir, `${name}-${String(width)}.png`) });
  }
}

test('doc-workflow-ux: non-numeric input is rejected before PATCH with an explanation; a number is saved', async ({ page, browser }) => {
  await signIn(page);
  await page.setViewportSize({ width: 1440, height: 900 });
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

    await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.periodKey)}`);
    const quantity = cellAt(page, 0, 0);
    await expect(quantity).toBeVisible({ timeout: 60_000 });
    await shot(page, 'doc-open');
    await page.setViewportSize({ width: 1440, height: 900 });

    const patches: string[] = [];
    page.on('request', (request) => {
      if (request.method() === 'PATCH' && request.url().includes('/cells')) patches.push(request.postData() ?? '');
    });
    const before = (await quantity.innerText()).trim();

    for (const bad of ['abc', '1.2.3', '=1+1', '1e400', '12345678901234567890']) {
      await quantity.click();
      await page.keyboard.type(bad);
      await page.keyboard.press('Enter');
      await expect(page.locator('revo-grid .edit-input-wrapper')).toHaveCount(0, { timeout: 5_000 });
      await expect(page.getByText(/The value was not saved/).first(), `«${bad}» без пояснення`).toBeVisible({ timeout: 5_000 });
      await expect(quantity, `«${bad}» застосовано до комірки`).toHaveText(before);
    }
    await shot(page, 'numeric-rejected');
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.waitForTimeout(1_500);
    expect(patches, 'нечислове дійшло до PATCH').toEqual([]);

    await quantity.click();
    await page.keyboard.type('7');
    await page.keyboard.press('Enter');
    await expect(quantity).toHaveText('7', { timeout: 10_000 });
    await expect.poll(() => patches.length, { timeout: 10_000 }).toBeGreaterThan(0);
  } finally {
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});

/**
 * ✎ fx-doc-workflow-ux AC-5 (A-10): рядок статусу шапки має зарезервовану висоту — верх сітки НЕ зсувається, коли з'являється чип
 * розрахунку («Queued / Recalculating») після правки, і коли відмова збереження малює повідомлення. Цифри — у виводі тесту.
 */
test('doc-workflow-ux: the grid top does not move while the calculation chip changes state (A-10)', async ({ page, browser }) => {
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
    await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.periodKey)}`);
    await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
    await page.waitForTimeout(1_500);

    await page.evaluate(() => {
      const w = window as unknown as { __tops: number[] };
      w.__tops = [];
      const grid = document.querySelector('revo-grid');
      setInterval(() => {
        if (grid !== null) w.__tops.push(Math.round(grid.getBoundingClientRect().top * 10) / 10);
      }, 50);
    });
    await cellAt(page, 0, 0).click();
    await page.keyboard.type('9');
    await page.keyboard.press('Enter');
    await page.waitForTimeout(20_000);
    const tops = await page.evaluate(() => (window as unknown as { __tops: number[] }).__tops);
    const shift = Math.max(...tops) - Math.min(...tops);
    console.log(`A-10 chip state: samples=${String(tops.length)} min=${String(Math.min(...tops))} max=${String(Math.max(...tops))} shift=${String(shift)}px`);
    expect(shift, 'верх сітки зсунувся під час стану чипа розрахунку').toBeLessThanOrEqual(1);
    await shot(page, 'header-after-edit');
  } finally {
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});
/**
 * ✎ fx-doc-workflow-ux AC-5 (A-10, коорд. 07.12): верх сітки однаковий для КОЖНОГО стану чипа розрахунку (актуально / застаріло з
 * кнопкою / у черзі / збій з кнопкою): стан підміняється відповіддю `calc-status`, цифри — у виводі.
 */
test('doc-workflow-ux: the grid top is identical for every calculation chip state (A-10)', async ({ page, browser }) => {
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
    const url = `/documents/${String(arranged.documentId)}?periodKey=${String(arranged.periodKey)}`;
    const now = new Date().toISOString();
    const base = { calculatedAt: now, documentId: arranged.documentId, periodKey: arranged.periodKey, resultsStale: false, resultsStaleSince: null, resultsStaleUndetermined: null, staleMonths: [], year: null, activeJobs: [], lastFailure: null };
    const job = { currentPeriodKey: arranged.periodKey, estimatedStartAt: now, jobId: 'j1', kind: 'auto', own: false, percent: 0, queuePosition: 3, queuedAt: now, startedAt: null, startedByDisplayName: null, state: 'Queued' };
    const states: Record<string, unknown> = {
      upToDate: base,
      stale: { ...base, resultsStale: true, resultsStaleSince: now },
      queued: { ...base, activeJobs: [job] },
      // ✎ fx-e2e-b63: збій чип показує лише при `resultsStale !== false` (calcStatusModel, огляд B26) — інакше це «актуально», і
      // стан «збій з кнопкою» не перевірявся зовсім (e2e 48753526676: failed рендерився як upToDate).
      failed: { ...base, resultsStale: true, resultsStaleSince: now, lastFailure: { errorCode: 'ECR-CALC-0500', correlationId: 'abc', at: now, kind: 'auto', jobId: 'j0', periodKey: arranged.periodKey } },
    };
    let current = 'upToDate';
    await page.route('**/calc-status**', (route) => route.fulfill({ json: states[current] }));
    const tops: Record<string, number> = {};
    for (const name of Object.keys(states)) {
      current = name;
      await page.goto(url);
      await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
      // ✎ fx-e2e-b63: чип справді в стані, який міряємо (а не будь-якому) — інакше «однаковий верх» нічого не доводить.
      // ✎ doc-head-a2 (A″, вада 7): рутинне «Calculated» шапка не показує — для `upToDate` чипа немає зовсім.
      if (name === 'upToDate') await expect(page.getByTestId('calc-status')).toHaveCount(0, { timeout: 15_000 });
      else await expect(page.getByTestId('calc-status')).toHaveAttribute('data-calc-status', name, { timeout: 15_000 });
      await page.waitForTimeout(1_200);
      tops[name] = Math.round((await page.locator('revo-grid').first().boundingBox())!.y * 10) / 10;
      if (name === 'stale' || name === 'queued') await shot(page, `header-${name}`);
      await page.setViewportSize({ width: 1366, height: 900 });
    }
    console.log(`A-10 grid top by chip state: ${JSON.stringify(tops)}`);
    const values = Object.values(tops);
    expect(Math.max(...values) - Math.min(...values), `верх сітки різний за станами чипа: ${JSON.stringify(tops)}`).toBeLessThanOrEqual(1);
  } finally {
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});
/**
 * ✎ fx-doc-workflow-ux AC-0 (A-04): головна кнопка подання іде за ВІДКРИТИМ місяцем: неподаний листопад, відкрито грудень —
 * «Submit: December 2026», а найраніший неподаний (жовтень) названий підказкою. `DOCWF_BEFORE=1` — лише знімки (поведінка main: «November»).
 */
test('doc-workflow-ux: the primary Submit follows the viewed month, the earlier unsubmitted one is named (A-04)', async ({ page, browser }) => {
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
    // ✎ fx-e2e-main-regress-1215: місяці — з відповіді сервера, а не зашиті «December/October»: ті були правдою лише до
    // 15.12.2026 (ECR-Standard: жовтень закривається через 45 днів після кінця місяця — e2e 49428312991 отримав «November»).
    // Відкривається НАЙПІЗНІШИЙ неподаний період; раніший неподаний (ціль сервера, D-441) — найраніший.
    const reply = await page.request.get(
      `/api/v1/documents/${String(arranged.documentId)}/submission-target?sheetDefId=${String(arranged.sheetDefId)}&periodKey=${String(arranged.periodKey)}`,
    );
    expect(reply.status(), `submission-target: ${await reply.text()}`).toBe(200);
    const target = (await reply.json()) as { periods: { periodKey: number; submittable: boolean }[] };
    const submittable = target.periods.filter((item) => item.submittable).map((item) => item.periodKey).sort((a, b) => a - b);
    expect(submittable.length, `A-04 потребує двох неподаних відкритих періодів: ${JSON.stringify(target.periods)}`).toBeGreaterThanOrEqual(2);
    const earliest = submittable[0] ?? 0;
    const viewed = submittable[submittable.length - 1] ?? 0;
    await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(viewed)}`);
    const submit = page.getByTestId('document-submit');
    await expect(submit).toBeVisible({ timeout: 60_000 });
    await page.waitForTimeout(1_500);
    await shot(page, process.env['DOCWF_BEFORE'] === '1' ? 'ac0-before-submit-month' : 'ac0-after-submit-month');
    if (process.env['DOCWF_BEFORE'] === '1') return;
    await expect(submit).toHaveAttribute('data-period-key', String(viewed));
    await expect(submit).toContainText(monthName(viewed));
    await expect(page.getByTestId('submit-earlier-period')).toContainText(monthName(earliest));
  } finally {
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});
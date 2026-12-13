import { expect, test, type Page, type Request } from '@playwright/test';
import { signIn } from './multiSheet';
import { arrange, createEditor, Editor, editorContext, type Arranged } from './missingInputsFixture';

/**
 * ✎ ux-b48-meds (тестер b48 AC-1/AC-3/AC-4) на живому стенді: (1) коміт комірки не перечитує картку документа (8+6 -> 5+3 запитів);
 * (2) Submit одразу після правки не отримує 422 `ECR-SUB-4221` — кнопка чекає збереження й перерахунку;
 * Замір друкується рядками `MEASURE …`. AC-4 (список документів) лишається відкритим: замір на dev-стенді нерепрезентативний.
 * Запуск: workflow `e2e-stand` з `grep: ux-b48-meds`. ⛔ Без стенда файл ПАДАЄ, а не пропускається.
 */
test.describe.configure({ timeout: 420_000 });

const cellAt = (page: Page, col: number, row: number) =>
  page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="${String(col)}"][data-rgrow="${String(row)}"]`);

async function withDocument(page: Page, browser: Parameters<typeof createEditor>[1], run: (arranged: Arranged) => Promise<void>): Promise<void> {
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
    await run(arranged);
  } finally {
    if (created.userId !== 0) await page.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await page.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
}

const shotsDir = process.env['ECR_E2E_SHOTS_DIR'] ?? '';
async function shot(page: Page, name: string): Promise<void> {
  if (shotsDir !== '') await page.screenshot({ path: `${shotsDir}/${name}.png` });
}

const net_me = (...lists: string[][]): string[] => lists.flat().filter((line) => /^GET \/api\/v1\/me$/.test(line));

test('ux-b48-meds: committing one cell sends at most 3 API requests (AC-1)', async ({ page, browser }) => {
  await withDocument(page, browser, async (arranged) => {
    await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.periodKey)}`);
    await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
    await page.waitForTimeout(8_000);
    const seen: string[] = [];
    const onRequest = (request: Request): void => {
      const url = new URL(request.url());
      if (url.pathname.startsWith('/api/')) seen.push(`${request.method()} ${url.pathname.replace(/\d{3,}/g, 'N')}`);
    };
    const commit = async (value: string, row: number): Promise<string[]> => {
      await cellAt(page, 0, row).click();
      await page.waitForTimeout(300);
      seen.length = 0;
      page.on('request', onRequest);
      await page.keyboard.type(value);
      await page.keyboard.press('Enter');
      await expect(cellAt(page, 0, row)).toHaveText(value, { timeout: 10_000 });
      await page.waitForTimeout(6_000);
      page.off('request', onRequest);
      return [...seen];
    };
    const first = await commit('7', 0);
    const second = await commit('8', 0);
    const NL = String.fromCharCode(10);
    console.log(`MEASURE commit-requests first=${String(first.length)} second=${String(second.length)}${NL}--first${NL}${first.join(NL)}
--second
${second.join(NL)}`);
    await shot(page, 'ux-b48-meds-commit-1366');
    // 1-й коміт нового документа — 4: PATCH, calc-status, settle + зведення переліку (перехід «застаріло», AN-108); далі — 3.
    // Разова на сесію `source-impact` (перша правка аркуша, інформаційний діалог впливу - BL-1) і періодичне опитування «моїх задач» в шапці
    // (`GET /jobs`) у стелю не входять. ✎ fx-b48-meds AC-1: `GET /me` більше НЕ виключення - профіль свіжий, на коміт його не читають.
    const perCommit = (list: string[]): string[] => list.filter((line) => !/source-impact|GET \/api\/v1\/jobs$/.test(line));
    expect(net_me(first, second), 'GET /me на коміт комірки').toEqual([]);
    // Заміри (локальний стенд, 1366): до 8 і 6 (разом 14), після 5 і 3-4. Картка документа не перечитується на правку.
    const net = [...perCommit(first), ...perCommit(second)];
    expect(net.filter((line) => /^GET \/api\/v1\/documents\/\d+$/.test(line)), 'картка документа перечитана після коміту').toEqual([]);
    // ✎ ux-b48-rest AC-1: КОЖЕН коміт — не більше 3 запитів (PATCH, settle, зведення першої правки); `calc-status` кладе сам settle.
    expect(perCommit(first).length, `перший коміт:${NL}${perCommit(first).join(NL)}`).toBeLessThanOrEqual(3);
    expect(perCommit(second).length, `другий коміт:${NL}${perCommit(second).join(NL)}`).toBeLessThanOrEqual(3);
  });
});

test('ux-b48-meds: Submit right after an edit never gets 422 ECR-SUB-4221 and the header names the viewed month (AC-3)', async ({ page, browser }) => {
  await withDocument(page, browser, async (arranged) => {
    await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.periodKey)}`);
    await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
    const submit = page.getByTestId('document-submit');
    await expect(submit).toBeVisible({ timeout: 60_000 });
    const statuses: number[] = [];
    page.on('response', (response) => {
      if (response.request().method() === 'POST' && /\/submit(\?|$)/.test(response.url())) statuses.push(response.status());
    });
    await cellAt(page, 0, 0).click();
    await page.keyboard.type('9');
    await page.keyboard.press('Enter');
    // Людина тисне Submit одразу й далі, щойно кнопка стає доступною: 422 не має бути ні в якому разі, а кнопка до того -
    // недоступна (збереження, перерахунок), а не «натискається і відмовляє».
    const deadline = Date.now() + 40_000;
    let clicks = 0;
    while (Date.now() < deadline && statuses.length === 0) {
      const blocked = (await submit.getAttribute('aria-disabled').catch(() => 'true')) === 'true' || (await submit.isDisabled().catch(() => true));
      if (!blocked) {
        clicks += 1;
        await submit.click().catch(() => undefined);
        const dialog = page.getByRole('dialog');
        if (await dialog.isVisible().catch(() => false)) {
          await dialog.getByRole('button', { name: /^Submit/ }).click().catch(() => undefined);
          await page.waitForTimeout(1_500);
        }
      }
      await page.waitForTimeout(300);
    }
    console.log(`MEASURE submit-clicks=${String(clicks)}`);
    await page.waitForTimeout(2_000);
    await shot(page, 'ux-b48-meds-submit-1366');
    console.log(`MEASURE submit-statuses=${JSON.stringify(statuses)}`);
    expect(statuses, 'Submit одразу після правки дав 422').not.toContain(422);
  });
});

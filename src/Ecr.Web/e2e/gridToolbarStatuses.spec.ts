import { expect, test, type Page, type Route } from '@playwright/test';
import { signIn } from './multiSheet';
import { arrange, createEditor, Editor, editorContext, type Arranged } from './missingInputsFixture';

/**
 * 22.12 (#1474, e2e 51028933753): «Retry save» and «Discard» appeared in the toolbar after a failed save, wrapped it to a second line
 * and the table jumped by 32 px. The rule, not that one case: nothing that comes and goes while a person works moves the grid -
 * statuses × en/ru/kz × 1366 and 1600 px, with the inspector open and closed. Grid top within 1 px of the calm state.
 * ⛔ Without a stand the file FAILS (sign-in and API calls), it does not skip (honesty-guard).
 */
test.describe.configure({ timeout: 600_000 });

const Languages = ['en', 'ru', 'kz'] as const;
const Widths = [1366, 1600] as const;
const Cells = '**/api/v1/documents/*/cells';
const cellAt = (page: Page, col: number, row: number) =>
  page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgcol="${String(col)}"][data-rgrow="${String(row)}"]`);
const gridTop = async (page: Page): Promise<number> => Math.round((await page.locator('revo-grid').first().boundingBox())!.y * 10) / 10;

/** The language is a preference of the signed-in user, kept on the server; `en` is put back in `finally`. */
async function setLanguage(page: Page, language: string): Promise<void> {
  const answer = await page.request.put('/api/v1/me/preferences/language', { headers: { 'Content-Type': 'application/json' }, data: JSON.stringify(language) });
  expect(answer.ok(), `language ${language}: ${String(answer.status())}`).toBe(true);
}

async function edit(page: Page, value: string): Promise<void> {
  await cellAt(page, 0, 0).click();
  await page.keyboard.type(value);
  await page.keyboard.press('Enter');
}

test('gridToolbarStatuses: saving and a failed save keep the grid in place — en/ru/kz × 1366/1600 × panel', async ({ page: admin, browser }) => {
  await signIn(admin);
  const created = { roleId: 0, userId: 0 };
  const lines: string[] = [];
  const moved: string[] = [];
  try {
    Object.assign(created, await createEditor(admin, browser));
    const editor = await editorContext(browser, Editor.password);
    let doc: Arranged;
    try {
      doc = await arrange(admin, editor.request);
    } finally {
      await editor.close();
    }

    const state = await admin.context().storageState();
    for (const language of Languages) {
      await setLanguage(admin, language);
      for (const width of Widths) {
        for (const panel of ['', '&panel=issues']) {
          const context = await browser.newContext({ storageState: state, viewport: { width, height: 900 } });
          const page = await context.newPage();
          await page.goto(`/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}${panel}`);
          await expect(cellAt(page, 0, 0)).toBeVisible({ timeout: 60_000 });
          await expect(page.locator('[data-grid-toolbar] [data-tq-add]').first()).toBeVisible({ timeout: 30_000 });
          await expect(page.locator('html')).toHaveAttribute('lang', language === 'kz' ? /^(kz|kk)$/ : language);
          await page.waitForTimeout(1_500);
          const calm = await gridTop(page);
          const check = async (what: string): Promise<void> => {
            await page.waitForTimeout(500);
            const now = await gridTop(page);
            const line = `${language} ${String(width)}${panel === '' ? '' : ' panel'} ${what}: ${String(calm)} -> ${String(now)}`;
            lines.push(line);
            if (Math.abs(now - calm) > 1) moved.push(line);
          };

          // «Saving…»: the answer is held back.
          let release: () => void = () => undefined;
          const held = new Promise<void>((resolve) => { release = resolve; });
          await page.route(Cells, async (route: Route) => {
            if (route.request().method() !== 'PATCH') return route.continue();
            await held;
            return route.fulfill({ status: 400, contentType: 'application/problem+json', json: { type: 'about:blank', title: 'Refused', status: 400, detail: 'The server refused the edit', code: 'ECR-VAL-0400' } });
          });
          await edit(page, '9');
          await expect(page.locator('[data-save-status="saving"]').first()).toBeVisible({ timeout: 15_000 });
          await check('saving');

          // A failed save: the chip, «Retry save», «Discard».
          release();
          await expect(page.getByTestId('grid-retry-save').first()).toBeVisible({ timeout: 15_000 });
          await expect(page.locator('[data-grid-toolbar] [data-testid="grid-retry-save"]')).toHaveCount(0);
          await check('failed save');
          await page.screenshot({ path: `test-results/grid-toolbar-statuses/${language}-${String(width)}${panel === '' ? '' : '-panel'}.png` });

          await page.getByTestId('grid-discard-unsaved').first().click();
          await expect(page.getByTestId('grid-retry-save')).toHaveCount(0);
          await check('discarded');
          expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth), 'no horizontal page scroll').toBe(true);
          await context.close();
        }
      }
    }
    console.log(`gridToolbarStatuses: ${lines.join(' | ')}`);
    expect(moved, `the grid moved: ${moved.join(' | ')}`).toEqual([]);
  } finally {
    await setLanguage(admin, 'en');
    if (created.userId !== 0) await admin.request.put(`/api/v1/users/${String(created.userId)}/roles`, { data: { roleCodes: [] } });
    if (created.roleId !== 0) await admin.request.delete(`/api/v1/roles/${String(created.roleId)}`);
  }
});

import { expect, test, type Page, type Route } from '@playwright/test';
import { firstDataCell } from './gridCells';

/**
 * F381: a page left open while its project was moved to another version of the template. The number typed there is not saved under the column
 * of the new version; the page reads itself anew, keeps the number on the screen, and the person's own Ctrl+S saves it.
 *
 * ⚠ No project of the stand is moved: the browser gives the page the number of another version with the slice (`page.route`), as if it was read
 * before a move. The refusal and the saving are of the real server.
 */
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const DocumentId = process.env['ECR_E2E_DOCUMENT'] ?? '';
/** The stand may have one version only, with id 1: the other one is a number no version has. */
const Other = 100_000;
interface Sent { status: number; key: string | null; version: number | null }

test.beforeAll(() => {
  expect(PeriodKey !== '' && DocumentId !== '', 'no stand: tools/e2e-stand.ps1 sets ECR_E2E_PERIOD and ECR_E2E_DOCUMENT').toBe(true);
});

test('F381: a number typed on a page of the former version is refused, stays on the screen and is saved by Ctrl+S', async ({ page }) => {
  test.setTimeout(150_000);
  const login = await page.request.post('/api/v1/login/local', { data: Admin });
  expect(login.ok(), `login: ${String(login.status())}`).toBe(true);

  const slices = new RegExp(`/api/v1/documents/${DocumentId}/tables/\\d+(/compact)?(\\?|$)`);
  let current = 0;
  const former = async (route: Route): Promise<void> => {
    const response = await route.fetch();
    const text = await response.text();
    current = Number(/"templateVersionId":(\d+)/.exec(text)?.[1] ?? 0);
    await route.fulfill({ response, body: text.replace(/"templateVersionId":\d+/g, `"templateVersionId":${String(current + Other)}`) });
  };
  await page.route(slices, former);

  const sent: Sent[] = [];
  page.on('response', (response) => {
    if (response.request().method() !== 'PATCH' || !response.url().endsWith(`/documents/${DocumentId}/cells`)) return;
    const version = (response.request().postDataJSON() as { templateVersionId?: number }).templateVersionId ?? null;
    void response.json().catch(() => null).then((body: { messageKey?: string } | null) => {
      sent.push({ status: response.status(), key: body?.messageKey ?? null, version });
    });
  });

  await page.goto(`/documents/${DocumentId}?periodKey=${PeriodKey}`);
  const cell = firstDataCell(page.locator('revo-grid').first());
  await expect(cell).toBeVisible({ timeout: 30_000 });
  expect(current, 'the slice says no version').toBeGreaterThan(0);
  // From here on the page can read the version of the server: it must do so by itself.
  await page.unroute(slices, former);
  let loads = 0;
  page.on('load', () => { loads += 1; });
  const readAnew = page.waitForResponse((response) => slices.test(response.url()) && response.request().method() === 'GET', { timeout: 30_000 });

  const value = String(100 + Math.floor(Math.random() * 800));
  await type(page, value);
  await expect.poll(() => sent, { timeout: 30_000 }).toEqual([{ status: 409, key: 'err.ECR-DOC-4091.structureChanged', version: current + Other }]);
  await readAnew;
  await expect(cell).toContainText(value);

  // Nothing goes again by itself: longer than the pause of the autosave.
  await page.waitForTimeout(6_000);
  expect(sent, 'sent again without the person').toHaveLength(1);
  await expect(cell, 'the typed number left the screen').toContainText(value);

  await cell.click();
  await page.keyboard.press('Control+s');
  await expect.poll(() => sent.slice(1), { timeout: 30_000 }).toEqual([{ status: 200, key: null, version: current }]);
  expect(loads, 'the page was reloaded').toBe(0);

  await page.reload();
  await expect(cell).toContainText(value, { timeout: 30_000 });
});

async function type(page: Page, value: string): Promise<void> {
  await firstDataCell(page.locator('revo-grid').first()).click();
  await page.keyboard.press('Enter');
  await expect(page.locator('.edit-input-wrapper input')).toBeFocused();
  await page.keyboard.type(value);
  await page.keyboard.press('Enter');
  await expect(page.locator('.edit-input-wrapper')).toHaveCount(0);
}

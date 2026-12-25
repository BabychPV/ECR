import { expect, test, type Page } from '@playwright/test';
import { submitWhenRecalcDone } from './calcIdle';
import { createMultiSheetDocument, signIn } from './multiSheet';

/**
 * fx-approve-outdated: the dialog in which a person approves a submitted sheet whose numbers got out of date. The document, its
 * submission and the approval are real; what is out of date is put into the answer of the server, because a stand calculates again at
 * once. The refusal by the server itself is proven in `MethodologyScriptEndToEndTests.ApproveOutdated.cs`.
 * ⛔ Without a stand the file FAILS (sign-in and API calls), it does not skip (honesty-guard).
 */
test.describe.configure({ timeout: 240_000 });

const Hash = 'e2e0000000000000000000000000beef';
const Widths = [1366, 1600] as const;

async function setLanguage(page: Page, language: string | null): Promise<void> {
  const response =
    language === null
      ? await page.request.delete('/api/v1/me/preferences/language')
      : await page.request.put('/api/v1/me/preferences/language', { data: JSON.stringify(language), headers: { 'Content-Type': 'application/json' } });
  expect([200, 204, 404], `language: ${String(response.status())}`).toContain(response.status());
}

test('approveOutOfDate: the dialog says what changed and what to do, fits at 1366 and 1600 in three languages, and sends what was confirmed', async ({ page }, testInfo) => {
  await signIn(page);
  const doc = await createMultiSheetDocument(page, 3, 1, `E2E out of date ${String(Date.now())}`);
  const [sheetDefId = 0, second = 0, third = 0] = doc.sheetDefIds;
  const submitted = await submitWhenRecalcDone(page.request, doc.documentId, { sheetDefId, periodKey: doc.periodKey, acknowledgeWarnings: true });
  expect(submitted.status(), await submitted.text()).toBe(204);

  const name = (text: string): { values: Record<string, string> } => ({ values: { en: text, ru: text, kz: text } });
  await page.route(/\/changes-since-submission\?/, async (route) => {
    const response = await route.fetch();
    const body = (await response.json()) as Record<string, unknown>;
    await route.fulfill({
      response,
      json: {
        ...body,
        outOfDate: {
          hash: Hash,
          state: 'changed',
          calculatedAt: '2026-01-10T08:00:00Z',
          changes: [
            { sheetDefId: second, sheetCode: 'S2', sheetName: name('Fuel of the boilers'), periodKey: doc.periodKey, changedAt: '2026-01-12T09:30:00Z', changedBy: 'Reader One', cause: 'UserEdit' },
          ],
          behind: [{ sheetDefId: third, sheetCode: 'S3', sheetName: name('Composition of the gas'), neverCalculated: false }],
          registries: [{ code: 'FUEL', name: { values: { en: 'Fuel properties', ru: 'Свойства топлива', kz: 'Отын қасиеттері' } }, changedAt: '2026-01-04T09:15:00Z' }],
          hiddenSheets: 2,
        },
      },
    });
  });
  const sent: unknown[] = [];
  page.on('request', (request) => {
    if (request.method() === 'POST' && /\/documents\/\d+\/approve$/.test(new URL(request.url()).pathname)) sent.push(request.postDataJSON());
  });

  try {
    for (const language of ['kz', 'ru', 'en'] as const) {
      await setLanguage(page, language);
      for (const width of Widths) {
        await page.setViewportSize({ width, height: width === 1366 ? 768 : 900 });
        await page.goto(`/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}`);
        await page.getByTestId('document-approve').click({ timeout: 60_000 });
        const dialog = page.getByRole('dialog');
        const warning = dialog.locator('[data-approve-out-of-date]');
        const where = `${language} ${String(width)}`;
        await expect(warning, where).toBeVisible({ timeout: 30_000 });
        // A change, a sheet that was not calculated again and changed reference data: three facts, one line each.
        await expect(warning.getByRole('listitem'), where).toHaveCount(3);
        await expect(warning, where).toContainText({ kz: 'Отын қасиеттері', ru: 'Свойства топлива', en: 'Fuel properties' }[language]);
        await expect(warning, where).toContainText('Fuel of the boilers');
        await expect(dialog.locator('[data-approve-out-of-date-hidden]'), where).toContainText('2');
        await expect(dialog, `${where}: no key without a text`).not.toContainText(/workflow\.|\{\w+\}/);
        const box = await dialog.boundingBox();
        expect(box !== null && box.x >= 0 && box.x + box.width <= width, `${where}: the dialog is inside the window`).toBe(true);
        const wide = await dialog.evaluate((element) => element.scrollWidth - element.clientWidth);
        expect(wide, `${where}: nothing is cut on the right`).toBeLessThanOrEqual(1);
        await testInfo.attach(`approve-out-of-date-${language}-${String(width)}`, { body: await page.screenshot(), contentType: 'image/png' });
      }
    }

    await page.getByRole('dialog').getByRole('button', { name: 'Approve the old numbers' }).click();
    await expect(page.getByRole('dialog')).toHaveCount(0, { timeout: 30_000 });
    expect(sent).toHaveLength(1);
    expect(sent[0]).toMatchObject({ sheetDefId, approved: true, confirmedOutOfDate: Hash });
  } finally {
    await setLanguage(page, null);
  }
});

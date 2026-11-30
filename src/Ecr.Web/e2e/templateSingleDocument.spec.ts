import { expect, test, type APIResponse } from '@playwright/test';
import { signIn } from './multiSheet';

/**
 * B151 / P-1129-ACCESS (AC-7): template card -> More -> Document limit: a number, kept after reload and returned by the
 * server; empty - no limit. Refusals (409) are covered by HTTP/Infra tests.
 */
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);
  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

test.describe('Шаблон «один документ на проєкт» (B151)', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  test('картка шаблону: дозволити один документ на проєкт і назад', async ({ page }) => {
    test.setTimeout(180_000);
    await signIn(page);
    const stamp = String(Date.now());
    const template = await ok<{ templateId: number }>(
      await page.request.post('/api/v1/templates', { data: { code: `E2ESingle${stamp}`, nameL10n: { en: `E2E single ${stamp}` } } }),
      'шаблон',
    );

    await page.goto(`/admin/templates/${String(template.templateId)}`);
    await expect(page.getByText('Documents per project')).toBeVisible({ timeout: 60_000 });
    await expect(page.getByText('Several', { exact: true })).toBeVisible();

    // P-1129-ACCESS (AC-7): the limit is a number (HSE401 = 3), empty - no limit.
    const setLimit = async (value: string): Promise<void> => {
      await page.getByRole('button', { name: 'More' }).click();
      await page.getByRole('menuitem', { name: /Document limit/ }).click();
      await page.getByLabel('Documents of this template per project').fill(value);
      await page.getByRole('dialog').getByRole('button', { name: 'Save' }).click();
      await expect(page.getByRole('dialog')).toHaveCount(0, { timeout: 30_000 });
    };

    await setLimit('3');
    await expect(page.getByText('Up to 3', { exact: true })).toBeVisible({ timeout: 30_000 });
    await page.reload();
    await expect(page.getByText('Up to 3', { exact: true })).toBeVisible({ timeout: 60_000 });
    const card = await ok<{ maxDocumentsPerProject: number | null; singleDocumentPerProject: boolean }>(
      await page.request.get(`/api/v1/templates/${String(template.templateId)}`),
      'card',
    );
    expect(card.maxDocumentsPerProject).toBe(3);
    expect(card.singleDocumentPerProject).toBe(false);

    await setLimit('');
    await expect(page.getByText('Several', { exact: true })).toBeVisible({ timeout: 30_000 });
  });
});

import { readFileSync, writeFileSync } from 'node:fs';
import { expect, test, type APIResponse, type Page } from '@playwright/test';
import { signIn } from './multiSheet';

/**
 * Пакет методологій на живому стенді: «Export…» на сторінці Methodologies → вибір методології прапорцем → файл
 * `<код>-<версія>.ecr-methodology.json`; «Import…» цього ж файла — методологія вже є з тим самим вмістом, тож рядок
 * «без змін», позначити його не можна і далі не пройти (нічого не пишеться); той самий файл під НОВИМ кодом → нова
 * методологія з версією-чернеткою, посилання веде в редактор скрипта.
 *
 * Фікстура — через API: бібліотека-скрипт, опублікована (перелік показує лише опубліковані версії).
 *
 * Без стенда — пропуск. Стенд: `tools/e2e-stand.ps1`.
 */
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

async function arrange(page: Page): Promise<{ methodologyId: number; versionId: number; code: string }> {
  const code = `E2E_PKG_${String(Date.now())}`;
  const methodology = await ok<{ id: number }>(
    await page.request.post('/api/v1/methodologies', {
      data: { code, nameL10n: { en: `E2E package ${code}` }, kind: 2, group: 'E2E' },
    }),
    'методологія',
  );
  const version = await ok<{ id: number }>(
    await page.request.post(`/api/v1/methodologies/${String(methodology.id)}/versions`, {
      data: { versionNumber: '1.0', copyFromVersionId: null, level: 'Configuration', engine: 'Script' },
    }),
    'версія',
  );
  const base = `/api/v1/methodologies/${String(methodology.id)}/versions/${String(version.id)}`;
  await ok(await page.request.put(`${base}/script`, { data: { text: 'const k = 5; function twice(a) = a * 2;' } }), 'скрипт');
  await ok(
    await page.request.post(`${base}/publish`, { data: { changeReason: 'e2e: пакет методологій', effectiveFrom: '2020-01-01' } }),
    'публікація',
  );

  return { methodologyId: methodology.id, versionId: version.id, code };
}

test.describe('Пакет методологій: експорт і імпорт', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  test('експорт вибраної методології → імпорт: те саме не пишеться, під новим кодом — нова чернетка', async ({ page }, testInfo) => {
    test.setTimeout(240_000);
    await signIn(page);
    const { code } = await arrange(page);

    // Експорт: нічого не відмічено, кнопка вимкнена; після вибору — файл.
    await page.goto('/admin/methodologies');
    await page.getByTestId('methodology-package-export').click();
    const exportDialog = page.getByRole('dialog');
    const run = exportDialog.locator('[data-mpkg-export-run]');
    await expect(run).toBeDisabled();
    await exportDialog.locator('[data-mpkg-export-search]').fill(code);
    const exportRow = exportDialog.locator(`[data-mpkg-export-row="${code}"]`);
    await expect(exportRow).toBeVisible({ timeout: 30_000 });
    await exportRow.getByRole('checkbox').check();
    await expect(run).toBeEnabled();
    const [download] = await Promise.all([page.waitForEvent('download'), run.click()]);
    expect(download.suggestedFilename()).toBe(`${code}-1.0.ecr-methodology.json`);
    const file = await download.path();
    await expect(exportDialog).toBeHidden({ timeout: 30_000 });

    // Імпорт того самого файла: вміст уже є — рядок «без змін», позначити не можна, далі не пройти.
    await page.getByTestId('methodology-package-import').click();
    const dialog = page.getByRole('dialog');
    await dialog.locator('input[type="file"]').setInputFiles(file);
    const same = dialog.locator(`[data-mpkg-import-row="${code}"]`);
    await expect(same).toHaveAttribute('data-mpkg-action', 'unchanged', { timeout: 30_000 });
    await expect(same.getByRole('checkbox')).toBeDisabled();
    await expect(dialog.locator('[data-mpkg-import-next]')).toBeDisabled();

    // Той самий пакет під новим кодом: нова методологія, нічого не відмічено наперед.
    const copyCode = `${code}_COPY`;
    const packageBody = JSON.parse(readFileSync(file, 'utf8')) as { methodologies: { code: string }[] };
    expect(packageBody.methodologies).toHaveLength(1);
    packageBody.methodologies[0]!.code = copyCode;
    const copyFile = testInfo.outputPath('copy.ecr-methodology.json');
    writeFileSync(copyFile, JSON.stringify(packageBody));
    await dialog.locator('input[type="file"]').setInputFiles(copyFile);

    const fresh = dialog.locator(`[data-mpkg-import-row="${copyCode}"]`);
    await expect(fresh).toHaveAttribute('data-mpkg-action', 'createMethodology', { timeout: 30_000 });
    await expect(fresh.getByRole('checkbox')).not.toBeChecked();
    await fresh.getByRole('checkbox').check();
    await dialog.locator('[data-mpkg-import-next]').click();

    // Окреме підтвердження, потім запис.
    await expect(dialog.locator('[data-mpkg-confirm]')).toBeVisible();
    await dialog.locator('[data-mpkg-confirm-run]').click();
    await expect(dialog.locator('[data-mpkg-done="imported"]')).toBeVisible({ timeout: 60_000 });

    // Посилання веде в редактор скрипта нової чернетки.
    await dialog.locator(`[data-mpkg-open-draft="${copyCode}"]`).click();
    await expect(page).toHaveURL(/\/admin\/methodologies\/\d+\/versions\/\d+\/script$/);
  });
});

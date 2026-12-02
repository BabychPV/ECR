import { expect, test, type APIResponse, type Page } from '@playwright/test';
import { signIn } from './multiSheet';

/**
 * Пакет шаблону на живому стенді: експорт опублікованої версії (кнопка «Export» на картці шаблону → файл
 * `<код>-<версія>.ecr-template.json`) і імпорт цього ж файла назад — НОВОЮ чернеткою того самого шаблону: «Import template»
 * на переліку шаблонів → файл → сухий прогін (звіт: нова версія наявного шаблону, номер замінено на наступний вільний) →
 * «Import template» у діалозі → чернетка з'являється на картці шаблону й за посиланням «Open the draft».
 *
 * Фікстура — через API, як `templateLayout.spec.ts`: новий шаблон з одним аркушем, таблицею й колонкою, опублікований
 * (повтор ТОТОЖНОЇ ЧЕРНЕТКИ дав би `unchanged`, а не нову версію). Залежностей (довідників, типів дозволів) немає:
 * прапорці згод тут не потрібні — їх перевіряють компонентні тести.
 *
 * Без стенда — пропуск. Стенд: `tools/e2e-stand.ps1`.
 */
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

async function arrange(page: Page): Promise<{ templateId: number; versionId: number; code: string }> {
  const stamp = String(Date.now());
  const code = `E2EPkg${stamp}`;
  const template = await ok<{ templateId: number }>(
    await page.request.post('/api/v1/templates', { data: { code, nameL10n: { en: `E2E package ${stamp}` } } }),
    'шаблон',
  );
  const version = await ok<{ versionId: number }>(
    await page.request.post(`/api/v1/templates/${String(template.templateId)}/versions`, {
      data: { versionNumber: '1.0.0.0', cloneFromVersionId: null },
    }),
    'версія',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(
    await page.request.put(`${base}/sheets/S1`, {
      data: { nameL10n: { en: 'Sheet 1' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null },
    }),
    'аркуш',
  );
  const table = await ok<{ id: number }>(
    await page.request.put(`${base}/sheets/S1/tables/T1`, {
      data: { nameL10n: { en: 'Readings' }, ordinal: 0, layoutKind: 'Static', rowMode: 'Dynamic', maxDynamicRows: 50 },
    }),
    'таблиця',
  );
  await ok(
    await page.request.put(`${base}/tables/${String(table.id)}/columns/A`, {
      data: {
        headerL10n: { en: 'A' },
        ordinal: 0,
        dataType: 'Decimal',
        isRequired: false,
        isReadOnly: false,
        isHidden: false,
        precision: 18,
        scale: 2,
        defaultValue: null,
        displayFormat: null,
        lookupFilter: null,
        lookupRegistryDefId: null,
        styleId: null,
        unitId: null,
      },
    }),
    'колонка',
  );
  await ok(await page.request.post(`${base}/publish`, { data: { reason: 'e2e: пакет шаблону' } }), 'публікація');

  return { templateId: template.templateId, versionId: version.versionId, code };
}

test.describe('Пакет шаблону: експорт і імпорт', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  test('експорт версії → імпорт файла як нової чернетки того самого шаблону', async ({ page }) => {
    test.setTimeout(240_000);
    await signIn(page);
    const { templateId, versionId, code } = await arrange(page);

    // Експорт: кнопка біля версії на картці шаблону віддає файл `<код>-<версія>.ecr-template.json`.
    await page.goto(`/admin/templates/${String(templateId)}`);
    const exportButton = page.locator(`[data-template-export="${String(versionId)}"]`);
    await expect(exportButton, 'кнопка експорту біля версії').toBeVisible({ timeout: 30_000 });
    const [download] = await Promise.all([page.waitForEvent('download'), exportButton.click()]);
    expect(download.suggestedFilename()).toBe(`${code}-1.0.0.0.ecr-template.json`);
    const file = await download.path();

    // Імпорт: перелік шаблонів → «Import template» → файл.
    await page.goto('/admin/templates');
    await page.getByRole('button', { name: 'Import template' }).click();
    const dialog = page.getByRole('dialog');
    await expect(dialog.getByRole('heading', { name: /Step 1/ })).toBeVisible();
    await dialog.locator('input[type="file"]').setInputFiles(file);

    // Сухий прогін: нова версія НАЯВНОГО шаблону, номер 1.0.0.0 зайнятий — чернетка буде 1.0.0.1; нічого не відмічено, блокерів немає.
    await expect(dialog.getByRole('heading', { name: /Step 2/ })).toBeVisible({ timeout: 30_000 });
    const plan = dialog.locator('[data-tpl-template-plan="newVersionOfExisting"]');
    await expect(plan).toContainText(code);
    await expect(plan).toContainText('1.0.0.1');
    await expect(dialog.locator('[data-tpl-version-renamed]')).toBeVisible();
    await expect(dialog.locator('[data-tpl-section="blockers"]')).toHaveCount(0);

    const apply = dialog.locator('[data-tpl-import]');
    await expect(apply).toBeEnabled();
    await apply.click();

    // Успіх: повідомлення і посилання на створену чернетку.
    await expect(dialog.locator('[data-tpl-done="created"]')).toBeVisible({ timeout: 60_000 });
    await dialog.locator('[data-tpl-open-draft]').click();
    await expect(page).toHaveURL(new RegExp(`/admin/templates/${String(templateId)}/versions/\\d+$`));

    // Чернетка з'явилась на картці шаблону поруч з опублікованою.
    await page.goto(`/admin/templates/${String(templateId)}`);
    await expect(page.locator('[data-version-kind="draft"]')).toContainText('1.0.0.1', { timeout: 30_000 });
    await expect(page.locator('[data-template-timeline] li')).toHaveCount(2);
  });
});

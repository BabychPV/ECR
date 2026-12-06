import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type APIResponse, type Locator, type Page } from '@playwright/test';
import { CreatedPermitTypes } from './permitTypeCleanup';

/**
 * Оболонка діалогу й поле з підказкою (картка `integ-fx-ui-dialogs-fields`, AC-0; тестер 06.12, G1/G2) — на живому
 * стенді, у справжньому Chromium (розкладку jsdom не міряє):
 * - дизайнер, «Add row»: банер «дайте ключ / назву» зникає, а «Save row» лишається під курсором; `Enter` зберігає;
 * - «New permit», крок Details: «Valid from» і «Valid to» на одній лінії (було 278 проти 294 px), `Enter` = Next;
 * - «New template»: `Enter` зберігає, зайнятий код — під полем коду (а не тостом поверх підпису), `Esc` із введеним
 *   питає «Discard unsaved changes?».
 * Ширини 1366×768 і 1600×900. Знімки — лише коли задано `ECR_E2E_SHOTS_DIR` (локальний доказ картки; на CI — ні).
 *
 * Запуск: `tools/e2e-stand.ps1 -Grep "Dialog shell"`; на CI — workflow `e2e-stand` з `grep=Dialog shell`.
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const ShotsDir = process.env['ECR_E2E_SHOTS_DIR'] ?? '';
const ShotsTag = process.env['ECR_E2E_SHOTS_TAG'] ?? 'after';

const Sizes = [
  { width: 1366, height: 768 },
  { width: 1600, height: 900 },
] as const;

async function signIn(page: Page): Promise<void> {
  await page.goto('/login');
  await expect(page.getByRole('heading').first()).toBeVisible({ timeout: 30_000 });
  await page.getByLabel(/User name|Ім'я/i).fill(Admin.user);
  await page.getByRole('textbox', { name: /Password|Пароль/i }).fill(Admin.password);
  await page.keyboard.press('Enter');
  await page.waitForURL((url) => !url.pathname.startsWith('/login'), { timeout: 30_000 });
}

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

async function shot(page: Page, name: string): Promise<void> {
  if (ShotsDir === '') return;
  mkdirSync(ShotsDir, { recursive: true });
  const size = page.viewportSize();
  await page.screenshot({ path: join(ShotsDir, `${ShotsTag}-${name}-${String(size?.width ?? 0)}.png`) });
}

async function top(locator: Locator): Promise<number> {
  const box = await locator.boundingBox();
  expect(box, 'елемент не видно').not.toBeNull();

  return box?.y ?? 0;
}

/** Чернетка шаблону з фіксованою таблицею — вкладка «Rows» дизайнера пропонує «Add row». */
async function draftWithFixedTable(page: Page): Promise<string> {
  const stamp = String(Date.now());
  const template = await ok<{ templateId: number }>(
    await page.request.post('/api/v1/templates', { data: { code: `E2EDlg${stamp}`, nameL10n: { en: `E2E dialog ${stamp}` } } }),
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
      data: { nameL10n: { en: 'Table 1' }, ordinal: 0, layoutKind: 'Static', rowMode: 'Fixed', maxDynamicRows: null },
    }),
    'таблиця',
  );

  return `/admin/templates/${String(template.templateId)}/versions/${String(version.versionId)}?node=t:${String(table.id)}&tab=rows`;
}

/** Опублікований тип дозволу: майстер «New permit» пропонує лише опубліковані. */
async function publishedPermitType(page: Page, tracked: CreatedPermitTypes, name: string): Promise<void> {
  const code = tracked.track(`E2E_DLG_${String(Date.now())}`);
  const fresh = await ok<{ rowVersion: string }>(
    await page.request.post('/api/v1/permit-types', { data: { code, category: 'Air', nameL10n: { en: name } } }),
    'тип',
  );
  const column = (columnCode: string, order: number, key: boolean): Record<string, unknown> => ({
    code: columnCode, nameL10n: { en: columnCode }, dataType: 'String', unitId: null, required: key, key, group: null,
    precision: null, scale: null, listScope: null, listRegistryCode: null, siblingTableCode: null, choices: null, order,
  });
  const replaced = await ok<{ rowVersion: string }>(
    await page.request.put(`/api/v1/permit-types/${code}`, {
      data: {
        category: 'Air', nameL10n: { en: name }, rowVersion: fresh.rowVersion, rules: [],
        tables: [{ code: 'Points', nameL10n: { en: 'Points' }, order: 1, columns: [column('Name', 1, true)], rules: [] }],
      },
    }),
    'таблиця типу',
  );
  await ok(
    await page.request.post(`/api/v1/permit-types/${code}/publish`, {
      data: { reason: 'E2E: dialog shell permit type', rowVersion: replaced.rowVersion },
    }),
    'публікація типу',
  );
}

test.describe('Dialog shell', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає. Стенд: tools/e2e-stand.ps1.');

  const types = new CreatedPermitTypes();
  test.afterEach(async ({ page }) => {
    await types.cleanup(page);
  });

  for (const size of Sizes) {
    test(`Add row у дизайнері: Save не їде з-під курсора, Enter зберігає (${String(size.width)})`, async ({ page }) => {
      test.setTimeout(150_000);
      await page.setViewportSize(size);
      await signIn(page);
      await page.goto(await draftWithFixedTable(page));

      await page.getByRole('button', { name: 'Add row' }).click();
      const dialog = page.getByRole('dialog', { name: 'Add row' });
      await expect(dialog).toBeVisible({ timeout: 15_000 });
      const save = dialog.getByRole('button', { name: 'Save row' });
      await page.waitForTimeout(300);
      await shot(page, 'designer-add-row-open');
      const before = await top(save);

      await dialog.getByRole('textbox', { name: /^Row key/ }).fill('R1');
      await dialog.getByRole('textbox', { name: /^Label/ }).first().fill('Row one');
      await page.waitForTimeout(300);
      await shot(page, 'designer-add-row-filled');

      // Банер «чому не зберегти» зник — футер на тому самому місці.
      expect(Math.abs((await top(save)) - before), 'Save row зсунувся після зникнення банера').toBeLessThanOrEqual(1);
      await expect(save).toBeInViewport();

      const saved = page.waitForResponse((response) => response.request().method() === 'PUT' && /\/rows\/R1$/.test(response.url()));
      await page.keyboard.press('Enter');
      expect((await saved).status()).toBeLessThan(300);
      await expect(dialog).toBeHidden({ timeout: 15_000 });
    });

    test(`New permit: Valid from і Valid to на одній лінії, Enter = Next (${String(size.width)})`, async ({ page }) => {
      test.setTimeout(150_000);
      await page.setViewportSize(size);
      await signIn(page);
      const typeName = `E2E_ dialog permit ${String(Date.now())}`;
      await publishedPermitType(page, types, typeName);

      await page.goto('/admin/permits');
      await page.getByRole('button', { name: /^New permit$/ }).first().click();
      const dialog = page.getByRole('dialog', { name: /^New permit/ });
      await expect(dialog).toBeVisible({ timeout: 15_000 });
      await dialog.getByRole('radio', { name: new RegExp(typeName) }).check();
      await dialog.getByTestId('wizard-next').click();

      const from = dialog.getByRole('textbox', { name: /^Valid from/ });
      const to = dialog.getByRole('textbox', { name: /^Valid to/ });
      await expect(to).toBeVisible({ timeout: 15_000 });
      await page.waitForTimeout(300);
      await shot(page, 'permit-wizard-details');
      expect(Math.abs((await top(from)) - (await top(to))), 'Valid from і Valid to на різній висоті').toBeLessThanOrEqual(1);

      // Фокус — у першому полі кроку (A-18); Enter у порожньому номері = Next → підпис помилки під полем.
      await expect(dialog.getByRole('textbox', { name: /^Permit number/ })).toBeFocused();
      await page.keyboard.press('Enter');
      await expect(dialog.getByTestId('wizard-step-error')).toBeVisible();
    });

    test(`New template: Enter зберігає, зайнятий код — під полем, Esc питає (${String(size.width)})`, async ({ page }) => {
      test.setTimeout(120_000);
      await page.setViewportSize(size);
      await signIn(page);
      const taken = `E2ETaken${String(Date.now())}`;
      await ok(await page.request.post('/api/v1/templates', { data: { code: taken, nameL10n: { en: taken } } }), 'шаблон');

      await page.goto('/admin/templates');
      await page.getByRole('button', { name: /^New template$/ }).first().click();
      const dialog = page.getByRole('dialog', { name: 'New template' });
      await expect(dialog).toBeVisible({ timeout: 15_000 });

      await dialog.getByRole('textbox', { name: /^Code/ }).fill(taken);
      await dialog.getByRole('textbox', { name: /^Name/ }).first().fill('Duplicate');
      const refused = page.waitForResponse((response) => response.request().method() === 'POST' && response.url().endsWith('/api/v1/templates'));
      await page.keyboard.press('Enter');
      expect((await refused).status()).toBeGreaterThanOrEqual(400);

      // Відмова — підписом під полем коду (`aria-invalid`), а не тостом поверх підпису.
      await expect(dialog.getByRole('textbox', { name: /^Code/ })).toHaveAttribute('aria-invalid', 'true');
      await page.waitForTimeout(300);
      await shot(page, 'new-template-error');

      await page.keyboard.press('Escape');
      await expect(dialog.getByText('Discard unsaved changes?')).toBeVisible();
      await shot(page, 'new-template-discard');
      await dialog.getByRole('button', { name: 'Discard' }).click();
      await expect(dialog).toBeHidden({ timeout: 15_000 });
    });
  }
});

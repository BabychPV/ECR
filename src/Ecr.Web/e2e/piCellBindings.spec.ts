import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import { expect, test, type APIRequestContext, type APIResponse, type Page } from '@playwright/test';

/**
 * ✎ integ-pi-binding-next (D-603): прив'язки комірок до PI у дизайнері шаблону на живому стенді.
 *
 * - AC-0/AC-3: чернетка власного шаблону — «Прив'язати до PI…» → «Перевірити» (результат у полі зору) → підтвердити
 *   12 місяців → перелік однією групою → правка показує назву сутності → «Зняти всі» → чернетку відкинуто (204).
 * - AC-1/AC-U: річна розкладка (`YearWithMonthColumns`, «місяці в колонках») — вкладка «PI» пояснює, чому прив'язки
 *   немає, і не пропонує дії; рішення — сервера (`cell-binding-support`).
 * - AC-4: «N днів до кінця місяця» = 45 — поле лишає введене, пояснює межу 1…28, кнопки не приймають вікно.
 *
 * ⚠ Сутність і тег кладе стенд (`tools/e2e/pi-raw-data-seed.sql`, `ECR_E2E_PI_ENTITY`). Шаблони — власні (унікальний
 * `stamp`), чернетки сценарій відкидає сам. Запуск: `tools/e2e-stand.ps1 … -Grep "прив'язки PI"`.
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const EntityId = process.env['ECR_E2E_PI_ENTITY'] ?? '';
const Tag = '\\\\E2E\\Plant\\Stack01|CO';
const ShotsDir = process.env['ECR_E2E_SHOTS'] ?? '';
const Viewports = [
  { width: 1366, height: 768 },
  { width: 1600, height: 900 },
] as const;

test.describe("прив'язки PI", () => {
  test.skip(EntityId === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  for (const viewport of Viewports) {
    test(`прив'язки PI: прив'язати рядок, групою зняти, відкинути чернетку (${String(viewport.width)})`, async ({ page }) => {
      test.slow();
      await page.setViewportSize(viewport);
      await signIn(page);
      const draft = await draftTemplate(page.request, 'PerPeriodInstance', false);
      const entity = await entityLabel(page.request);

      try {
        await page.goto(`${draft.href}&tab=pi`);
        const panel = page.getByTestId('pi-bindings-panel');
        await expect(panel).toBeVisible({ timeout: 60_000 });
        await expect(page.getByTestId('pi-bindings-not-supported')).toHaveCount(0);

        await page.getByTestId('pi-bindings-bind-row').first().click();
        const modal = page.getByTestId('binding-modal');
        await expect(modal).toBeVisible();
        await modal.getByRole('textbox', { name: 'Source entity' }).click();
        await page.getByRole('option', { name: entity }).click();
        await modal.getByRole('textbox', { name: 'PI tag' }).click();
        await page.getByRole('option', { name: new RegExp(`^${escapeRegExp(Tag)}`) }).first().click();

        // AC-2: після «Перевірити» результат — у полі зору (без ручного скролу), з фокусом.
        await modal.getByTestId('binding-check').click();
        const result = modal.getByTestId('binding-check-result');
        await expect(result).toBeVisible({ timeout: 30_000 });
        await expect(result).toBeInViewport();
        await expect(result).toBeFocused();
        await shot(page, 'check', viewport.width);

        await modal.getByTestId('binding-confirm').click();
        await expect(modal).toBeHidden({ timeout: 30_000 });

        // AC-2: 12 прив'язок рядка — одна група «M1–M12».
        const group = panel.locator('[data-binding-group]');
        await expect(group).toHaveCount(1, { timeout: 30_000 });
        await expect(group).toHaveAttribute('data-binding-count', '12');
        await expect(group).toContainText('M1–M12');
        await shot(page, 'list', viewport.width);

        // AC-2: правка однієї комірки — назва сутності, не id.
        await panel.getByTestId('pi-bindings-group-toggle').click();
        await expect(panel.locator('[data-binding]')).toHaveCount(12);
        await panel.locator('[data-binding]').first().getByRole('button', { name: 'Edit' }).click();
        await expect(page.getByTestId('binding-source')).toContainText(entity.split(' · ')[0] ?? entity, { timeout: 30_000 });
        await page.keyboard.press('Escape');

        // AC-0: «Зняти всі» → жодної прив'язки → чернетку відкинуто, сирий мапінг не тримає.
        await panel.locator('[data-binding-group]').getByRole('button', { name: /Remove all/ }).click();
        await page.getByRole('dialog').getByRole('button', { name: 'Remove binding' }).last().click();
        await expect(panel.locator('[data-binding-group]')).toHaveCount(0, { timeout: 30_000 });
      } finally {
        const discarded = await page.request.delete(`/api/v1/template-versions/${String(draft.versionId)}`);
        expect(discarded.status(), `відкинути чернетку: ${await discarded.text()}`).toBe(204);
      }
    });
  }

  test("прив'язки PI: річна розкладка (місяці в колонках) — пояснення замість дії", async ({ page }) => {
    test.slow();
    await signIn(page);
    const draft = await draftTemplate(page.request, 'MonthsInColumns', true);

    try {
      const support = await ok<{ bindable: boolean; reasonKey: string | null }>(
        await page.request.get(`/api/v1/tables/${String(draft.tableId)}/cell-binding-support`),
        'підтримка прив\'язки',
      );
      expect(support).toMatchObject({ bindable: false, reasonKey: 'piBinding.routedTable' });

      await page.goto(`${draft.href}&tab=pi`);
      const notice = page.getByTestId('pi-bindings-not-supported');
      await expect(notice).toBeVisible({ timeout: 60_000 });
      await expect(notice).not.toContainText('piBinding.');
      await expect(page.getByTestId('pi-bindings-bind-row')).toHaveCount(0);
      await shot(page, 'routed', 1366);
    } finally {
      await page.request.delete(`/api/v1/template-versions/${String(draft.versionId)}`);
    }
  });

  test("прив'язки PI: N днів до кінця місяця поза 1…28 — повідомлення, не мовчазне відкидання", async ({ page }) => {
    test.slow();
    await signIn(page);
    const draft = await draftTemplate(page.request, 'PerPeriodInstance', false);

    try {
      await page.goto(`${draft.href}&tab=pi`);
      await page.getByTestId('pi-bindings-bind-row').first().click();
      const modal = page.getByTestId('binding-modal');
      await expect(modal).toBeVisible({ timeout: 30_000 });
      await modal.getByTestId('window-preset-monthEnd').click();
      // AC-4 (LOW): одразу після вибору — не межі календарного місяця (таблиця або очікує, або вже нова).
      const start = modal.getByTestId('window-month-end-start');
      await start.fill('45');
      await start.blur();
      await expect(start).toHaveValue('45');
      await expect(start).toHaveAttribute('aria-invalid', 'true');
      await expect(modal).toContainText('28');
      await shot(page, 'days-range', 1366);
    } finally {
      await page.request.delete(`/api/v1/template-versions/${String(draft.versionId)}`);
    }
  });
});

interface Draft {
  readonly versionId: number;
  readonly tableId: number;
  readonly href: string;
}

/** Чернетка власного шаблону: таблиця з рядком R1 і 12 місячними колонками; `year` — розкладка «рік». */
async function draftTemplate(request: APIRequestContext, layoutKind: string, year: boolean): Promise<Draft> {
  const stamp = `${String(Date.now())}${String(Math.floor(Math.random() * 1000))}`;
  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2EPib${stamp}`, nameL10n: { en: `E2E PI bindings ${stamp}` } } }),
    'шаблон',
  );
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, {
      data: { versionNumber: '1.0.0.0', cloneFromVersionId: null },
    }),
    'версія',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  if (year) await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'розкладка «рік»');
  await ok(
    await request.put(`${base}/sheets/S1`, {
      data: { nameL10n: { en: 'Sheet 1' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null },
    }),
    'аркуш',
  );
  const table = await ok<{ id: number }>(
    await request.put(`${base}/sheets/S1/tables/T1`, {
      data: {
        nameL10n: { en: 'Flares' },
        ordinal: 0,
        layoutKind,
        rowMode: year ? 'Dynamic' : 'Fixed',
        maxDynamicRows: year ? 50 : null,
      },
    }),
    'таблиця',
  );
  for (let m = 1; m <= 12; m += 1) {
    await ok(
      await request.put(`${base}/tables/${String(table.id)}/columns/M${String(m)}`, {
        data: {
          headerL10n: { en: `Month ${String(m)}` },
          ordinal: m,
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
          isMonthColumn: true,
          monthNumber: m,
        },
      }),
      `колонка M${String(m)}`,
    );
  }
  if (!year) {
    await ok(
      await request.put(`${base}/tables/${String(table.id)}/rows/R1`, {
        data: { labelL10n: { en: 'Flare 1' }, ordinal: 1, rowKind: 'Item', parentRowKey: null, isReadOnly: false },
      }),
      'рядок',
    );
  }

  return {
    versionId: version.versionId,
    tableId: table.id,
    href: `/admin/templates/${String(template.templateId)}/versions/${String(version.versionId)}?node=t:${String(table.id)}`,
  };
}

/** Підпис сутності у виборі діалогу — як його будує клієнт (`displayName ?? code · dataSourceCode`). */
async function entityLabel(request: APIRequestContext): Promise<string> {
  const sources = await ok<{ id: number; code: string; displayName: string | null; dataSourceCode: string }[]>(
    await request.get('/api/v1/sources'),
    'сутності',
  );
  const entity = sources.find((s) => s.id === Number(EntityId));
  expect(entity, `сутність ${EntityId}`).toBeDefined();

  return `${entity!.displayName ?? entity!.code} · ${entity!.dataSourceCode}`;
}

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

async function shot(page: Page, name: string, width: number): Promise<void> {
  if (ShotsDir === '') return;
  mkdirSync(ShotsDir, { recursive: true });
  await page.screenshot({ path: join(ShotsDir, `pi-bindings-${name}-${String(width)}.png`) });
}

function escapeRegExp(text: string): string {
  return text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

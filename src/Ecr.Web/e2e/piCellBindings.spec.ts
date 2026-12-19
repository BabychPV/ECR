import { execFileSync } from 'node:child_process';
import { mkdirSync } from 'node:fs';
import path, { join } from 'node:path';
import { expect, test, type APIRequestContext, type APIResponse, type Locator, type Page } from '@playwright/test';

/**
 * ✎ integ-pi-binding-next (D-603): прив'язки комірок до PI у дизайнері шаблону на живому стенді.
 *
 * - AC-0/AC-3: чернетка власного шаблону — «Прив'язати до PI…» → «Перевірити» (результат у полі зору) → підтвердити
 *   12 місяців → перелік однією групою → правка показує назву сутності → «Зняти всі» → чернетку відкинуто (204).
 * - AC-1/AC-U: річна розкладка (`YearWithMonthColumns`, «місяці в колонках») — вкладка «PI» пояснює, чому прив'язки
 *   немає, і не пропонує дії; рішення — сервера (`cell-binding-support`).
 * - AC-3 (документ): опублікований власний шаблон, проєкт і документ — позначка PI у сітці, «Звідки це значення» з
 *   значенням PI (кладе `tools/e2e/pi-cell-binding-value.sql` у тимчасову базу стенда, як синк), ручне значення з
 *   причиною і повернення до PI.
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
      // Як на live: тег, за яким уже зібрано точки (стенд кладе їх для Tag), має свій мапінг, і його тримає прив'язка
      // опублікованої версії. Без цього сирий мапінг чернетки — єдине пояснення зібраних точок, і відкидання законно
      // відмовляє (огляд HIGH-3, CellBindingRemovalApiTests); перший прогін падав, повтор проходив — тест залежав від порядку.
      await bindPublished(page.request, await draftTemplate(page.request, 'PerPeriodInstance', false));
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
  test("прив'язки PI: документ — позначка в сітці, «Звідки це значення», ручне значення й повернення до PI", async ({ page }) => {
    test.slow();
    await page.setViewportSize({ width: 1366, height: 768 });
    await signIn(page);
    const doc = await boundDocument(page.request);

    await page.goto(`/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}`);
    await expect(page.locator('revo-grid:visible').first()).toBeVisible({ timeout: 60_000 });
    const bound = await cellUnder(page, doc.boundHeader);
    const plain = await cellUnder(page, doc.plainHeader);

    // Позначка PI — лише на прив'язаній комірці; значення, згортка й час — словами в `title`.
    await expect(bound).toHaveClass(/ecr-cell-pi/, { timeout: 30_000 });
    await expect(bound).toHaveAttribute('title', /650/);
    await expect(plain).not.toHaveClass(/ecr-cell-pi/);
    await shot(page, 'doc-marker', 1366);

    // «Звідки це значення»: блок прив'язки з тегом-вікном, значенням PI 650.
    await bound.click();
    await page.locator('[data-inspector-triggers]').getByRole('button', { name: /History/i }).click();
    const aside = page.getByRole('complementary');
    await aside.getByRole('tab').nth(2).click();
    const block = aside.locator(`[data-cell-binding="${String(doc.bindingId)}"]`);
    await expect(block).toBeVisible({ timeout: 30_000 });
    await expect(block.locator('[data-cell-binding-pi]')).toHaveText(/^650(\.0+)?/);
    await expect(block.locator('[data-cell-binding-override]')).toHaveCount(0);
    await shot(page, 'doc-source', 1366);

    // Ручне значення замість PI: причина обов'язкова, позначка ручного, сервер записав 700 і позначку.
    await bound.click();
    await page.waitForTimeout(200);
    await page.keyboard.type('700');
    await page.keyboard.press('Enter');
    const reason = page.locator('textarea[data-formula-override-reason]');
    await expect(reason, 'діалог причини').toBeVisible({ timeout: 10_000 });
    await reason.fill('Meter replaced on site');
    await page.locator('[data-formula-override-save]').click();
    await expect(reason).toBeHidden();
    await expect(bound).toHaveAttribute('data-formula-manual', 'true', { timeout: 15_000 });
    await expect(bound).toHaveClass(/ecr-cell-pi/);
    await expect
      .poll(async () => (await slice(page.request, doc)).rows[0]?.cells[doc.boundCode], { timeout: 30_000 })
      .toMatch(/^700(\.0+)?$/);

    // Повернути значення з PI: позначка ручного зникає, прив'язка лишається.
    await bound.click();
    await page.locator('[data-restore-formula]').click();
    await expect(bound).not.toHaveAttribute('data-formula-manual', 'true', { timeout: 30_000 });
    await expect(bound).toHaveClass(/ecr-cell-pi/);
    await expect
      .poll(async () => Object.keys((await slice(page.request, doc)).formulaOverride?.manualCells ?? {}).length, { timeout: 30_000 })
      .toBe(0);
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

interface BoundDocument {
  readonly documentId: number;
  readonly periodKey: number;
  readonly tableInstanceId: number;
  readonly bindingId: number;
  readonly boundCode: string;
  /** Заголовок колонки в сітці (`headerL10n`), за яким шукається комірка: індекс в'юпорта не збігається з порядком зрізу. */
  readonly boundHeader: RegExp;
  readonly plainHeader: RegExp;
}

interface SliceView {
  periodKey: number;
  columns: { code: string }[];
  rows: { rowKey: string; label: string | null; cells: Record<string, unknown> }[];
  sourceCells?: Record<string, { bindingId: number; piValue: string | number | null }> | null;
  formulaOverride?: { manualCells?: Record<string, unknown> | null } | null;
}

async function slice(request: APIRequestContext, doc: Pick<BoundDocument, 'documentId' | 'tableInstanceId'>): Promise<SliceView> {
  return ok<SliceView>(
    await request.get(`/api/v1/documents/${String(doc.documentId)}/tables/${String(doc.tableInstanceId)}`),
    'зріз',
  );
}

/**
 * Комірка рядка 0 під заголовком колонки. ⚠ `aria-colindex` (глобальний), не `data-rgcol` (у межах в'юпорта): підпис рядка
 * закріплено окремим в'юпортом, тож зсув «+1 на підпис» вказував на сусідній місяць (CI 50483228068) — як numberFormat.spec.ts.
 */
async function cellUnder(page: Page, header: RegExp): Promise<Locator> {
  const head = page.locator('revo-grid revogr-header .rgHeaderCell').filter({ hasText: header }).first();
  await expect(head, `заголовок ${String(header)}`).toBeVisible({ timeout: 60_000 });
  const index = await head.getAttribute('aria-colindex');
  expect(index, `aria-colindex заголовка ${String(header)}`).not.toBeNull();

  return page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgrow="0"][aria-colindex="${index ?? ''}"]`).first();
}

/** Публікує чернетку й прив'язує рядок R1 (усі місяці M1–M12) до тега стенда — як адміністратор на live. */
async function bindPublished(request: APIRequestContext, draft: Draft): Promise<{ bindings: { id: number; columnCode: string }[] }> {
  const base = `/api/v1/template-versions/${String(draft.versionId)}`;
  await ok(await request.post(`${base}/publish`, { data: { reason: "e2e: прив'язки PI" } }), 'публікація');

  const months = await ok<{ sheets: { tables: { id: number; columns: { id: number; code: string }[] }[] }[] }>(
    await request.get(`${base}/structure`),
    'структура',
  );
  const columns = months.sheets.flatMap((s) => s.tables).find((t) => t.id === draft.tableId)?.columns ?? [];
  return ok<{ bindings: { id: number; columnCode: string }[] }>(
    await request.post('/api/v1/cell-bindings', {
      data: {
        rowKey: 'R1',
        columnDefIds: columns.filter((c) => /^M\d+$/.test(c.code)).map((c) => c.id),
        sourceEntityId: Number(EntityId),
        sourceField: Tag,
        aggregation: 'Sum',
        isStep: false,
        window: null,
        allowManualOverride: true,
        dryRun: false,
      },
    }),
    "прив'язка рядка",
  );
}

/**
 * Власний опублікований шаблон (рядок R1 + 12 місячних колонок) → прив'язка рядка до тега стенда → проєкт, документ →
 * значення PI 650 для прив'язаної комірки відкритого місяця (`tools/e2e/pi-cell-binding-value.sql`, як кладе синк).
 */
async function boundDocument(request: APIRequestContext): Promise<BoundDocument> {
  const draft = await draftTemplate(request, 'PerPeriodInstance', false);
  const base = `/api/v1/template-versions/${String(draft.versionId)}`;
  // Колонка без прив'язки — для перевірки «позначка лише на прив'язаній».
  await ok(
    await request.put(`${base}/tables/${String(draft.tableId)}/columns/Q`, {
      data: {
        headerL10n: { en: 'Quantity' }, ordinal: 0, dataType: 'Decimal', isRequired: false, isReadOnly: false, isHidden: false,
        precision: 18, scale: 2, defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId: null,
        styleId: null, unitId: null,
      },
    }),
    'колонка Q',
  );
  const created = await bindPublished(request, draft);

  // Власна політика періодів і широке вікно проєкту: січень минулого року відкритий (як columnHeaderBadge.spec.ts) —
  // стандартна політика на стенді лишала обраний місяць замкненим («The period is locked»).
  const stamp = String(Date.now());
  const year = new Date().getUTCFullYear() - 1;
  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', {
      data: { code: `E2EPib${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 },
    }),
    'політика періодів',
  );
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy',
        code: `E2EPibPrj${stamp}`,
        nameL10n: { en: `E2E PI bindings ${stamp}` },
        periodKind: 'Monthly',
        timeZoneId: 'UTC',
        templateVersionId: draft.versionId,
        periodPolicyId: policy.id,
        year,
      },
    }),
    'проєкт',
  );
  await ok(
    await request.put(`/api/v1/projects/${String(project.projectId)}/window`, { data: { offsetDays: 3600, reason: 'e2e: wide project window' } }),
    'вікно проєкту',
  );
  await ok(await request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'активація проєкту');
  const structure = await ok<{ sheets: { id: number }[] }>(await request.get(`${base}/structure`), 'структура');
  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', {
      data: { projectId: project.projectId, sheetDefIds: structure.sheets.map((s) => s.id), templateVersionId: draft.versionId },
    }),
    'документ',
  );
  const periodKey = year * 100 + 1;
  const tables = await ok<{ tableInstanceId: number }[]>(
    await request.get(`/api/v1/documents/${String(document.documentId)}/tables?periodKey=${String(periodKey)}`),
    'таблиці',
  );
  const tableInstanceId = tables[0]?.tableInstanceId ?? 0;

  // Видима прив'язана комірка зрізу — та, яку показує сітка (колонки місяців у зрізі визначає сервер).
  const before = await slice(request, { documentId: document.documentId, tableInstanceId });
  const visible = before.columns.map((c) => c.code);
  const boundCode = Object.keys(before.sourceCells ?? {})
    .filter((key) => key.startsWith('R1:'))
    .map((key) => key.slice(3))
    .find((code) => visible.includes(code));
  expect(boundCode, `прив'язана видима комірка: ${JSON.stringify(before.sourceCells)}`).toBeDefined();
  const bindingId = created.bindings.find((b) => b.columnCode === boundCode)?.id ?? 0;
  expect(bindingId).toBeGreaterThan(0);
  const seeded = seedPiValue(bindingId, tableInstanceId, before.periodKey, 650);

  // Значення PI дійшло до зрізу (той самий API, що читає сітка) — інакше назвати, що саме не збіглося.
  await expect
    .poll(async () => (await slice(request, { documentId: document.documentId, tableInstanceId })).sourceCells?.[`R1:${boundCode!}`]?.piValue ?? null, {
      timeout: 30_000,
      message: `значення PI у зрізі: екземпляр ${String(tableInstanceId)}, період ${String(before.periodKey)}, прив'язка ${String(bindingId)}; sqlcmd: ${seeded}`,
    })
    .toMatch(/^650(\.0+)?$/);

  expect(visible, 'колонка без прив\'язки').toContain('Q');

  return {
    documentId: document.documentId,
    periodKey: before.periodKey,
    tableInstanceId,
    bindingId,
    boundCode: boundCode!,
    boundHeader: new RegExp(`^\\s*Month ${boundCode!.slice(1)}(?!\\d)`),
    plainHeader: /^\s*Quantity/,
  };
}

function seedPiValue(bindingId: number, tableInstanceId: number, periodKey: number, value: number): string {
  const server = process.env['ECR_E2E_SQL_SERVER'] ?? '';
  const database = process.env['ECR_E2E_SQL_DATABASE'] ?? '';
  const login = process.env['ECR_E2E_SQL_LOGIN'] ?? '';
  expect(server, 'ECR_E2E_SQL_SERVER (tools/e2e-stand.ps1)').not.toBe('');
  expect(database, 'ECR_E2E_SQL_DATABASE (tools/e2e-stand.ps1)').not.toBe('');
  const script = path.resolve(process.cwd(), '..', '..', 'tools', 'e2e', 'pi-cell-binding-value.sql');
  const args = ['-S', server, ...(login === '' ? ['-E'] : ['-U', login]), '-C', '-b', '-d', database, '-i', script, '-v',
    `BindingId=${String(bindingId)}`, `TableInstanceId=${String(tableInstanceId)}`, `PeriodKey=${String(periodKey)}`,
    `Value=${String(value)}`];
  try {
    return execFileSync('sqlcmd', args, { encoding: 'utf8', stdio: 'pipe' }).replace(/\s+/g, ' ').trim();
  } catch (error) {
    const failure = error as { stdout?: string; stderr?: string };
    throw new Error(`sqlcmd (значення PI): ${failure.stdout ?? ''} ${failure.stderr ?? ''}`);
  }
}

function escapeRegExp(text: string): string {
  return text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

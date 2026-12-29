import { execFileSync } from 'node:child_process';
import { mkdirSync } from 'node:fs';
import path, { join } from 'node:path';
import { expect, test, type APIRequestContext, type APIResponse, type Locator, type Page } from '@playwright/test';

/**
 * ✎ integ-pi-binding-next (D-603): cell bindings to PI in the template designer on a live stand.
 *
 * - AC-0/AC-3: own template draft — "Bind to PI…" → "Check" (result in view) → confirm
 *   12 months → the list shows one group → edit shows the entity name → "Remove all" → the draft is discarded (204).
 * - AC-1/AC-U: a yearly layout (`YearWithMonthColumns`, "months in columns") — the "PI" tab explains why there is no
 *   binding and offers no action; the server decides (`cell-binding-support`).
 * - AC-3 (document): own published template, project and document — the PI mark in the grid, "Where does this value come
 *   from" with the PI value (put by `tools/e2e/pi-cell-binding-value.sql` into the stand's temporary database, as the sync
 *   does), a manual value with a reason and the restore to PI.
 * - AC-4: "N days before month end" = 45 — the field keeps the input, explains the 1…28 range, the buttons reject the window.
 *
 * ⚠ The stand puts the entity and tag (`tools/e2e/pi-raw-data-seed.sql`, `ECR_E2E_PI_ENTITY`). Templates are own (unique
 * `stamp`), the scenario discards its drafts itself. Run: `tools/e2e-stand.ps1 … -Grep "PI bindings"`.
 */
const Admin = { user: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const EntityId = process.env['ECR_E2E_PI_ENTITY'] ?? '';
const Tag = '\\\\E2E\\Plant\\Stack01|CO';
const ShotsDir = process.env['ECR_E2E_SHOTS'] ?? '';
const Viewports = [
  { width: 1366, height: 768 },
  { width: 1600, height: 900 },
] as const;

test.describe('PI bindings', () => {
  test.skip(EntityId === '', 'ECR_E2E_OPTIONAL: no stand, nothing to check. Stand: tools/e2e-stand.ps1.');

  for (const viewport of Viewports) {
    test(`PI bindings: bind a row, remove as a group, discard the draft (${String(viewport.width)})`, async ({ page }) => {
      test.slow();
      await page.setViewportSize(viewport);
      await signIn(page);
      // As on live: a tag with already collected points (the stand puts them for Tag) has its own mapping, held by a binding
      // of a published version. Without it the draft's raw mapping is the only explanation of the collected points, and the
      // discard is rightly refused (review HIGH-3, CellBindingRemovalApiTests); the first run failed, the retry passed.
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

        // AC-2: after "Check" the result is in view (no manual scroll), with focus.
        await modal.getByTestId('binding-check').click();
        const result = modal.getByTestId('binding-check-result');
        await expect(result).toBeVisible({ timeout: 30_000 });
        await expect(result).toBeInViewport();
        await expect(result).toBeFocused();
        await shot(page, 'check', viewport.width);

        await modal.getByTestId('binding-confirm').click();
        await expect(modal).toBeHidden({ timeout: 30_000 });

        // AC-2: 12 bindings of the row — one group "M1–M12".
        const group = panel.locator('[data-binding-group]');
        await expect(group).toHaveCount(1, { timeout: 30_000 });
        await expect(group).toHaveAttribute('data-binding-count', '12');
        await expect(group).toContainText('M1–M12');
        await shot(page, 'list', viewport.width);

        // AC-2: editing one cell — the entity name, not the id.
        await panel.getByTestId('pi-bindings-group-toggle').click();
        await expect(panel.locator('[data-binding]')).toHaveCount(12);
        await panel.locator('[data-binding]').first().getByRole('button', { name: 'Edit' }).click();
        await expect(page.getByTestId('binding-source')).toContainText(entity.split(' · ')[0] ?? entity, { timeout: 30_000 });
        await page.keyboard.press('Escape');

        // AC-0: "Remove all" → no binding left → the draft is discarded, the raw mapping does not hold it.
        await panel.locator('[data-binding-group]').getByRole('button', { name: /Remove all/ }).click();
        await page.getByRole('dialog').getByRole('button', { name: 'Remove binding' }).last().click();
        await expect(panel.locator('[data-binding-group]')).toHaveCount(0, { timeout: 30_000 });
      } finally {
        const discarded = await page.request.delete(`/api/v1/template-versions/${String(draft.versionId)}`);
        expect(discarded.status(), `discard draft: ${await discarded.text()}`).toBe(204);
      }
    });
  }

  test('PI bindings: yearly layout (months in columns) — bound as any other table', async ({ page }) => {
    test.slow();
    await signIn(page);
    const draft = await draftTemplate(page.request, 'MonthsInColumns', true);

    try {
      const support = await ok<{ bindable: boolean; reasonKey: string | null }>(
        await page.request.get(`/api/v1/tables/${String(draft.tableId)}/cell-binding-support`),
        'binding support',
      );
      expect(support).toMatchObject({ bindable: true, reasonKey: null });

      await page.goto(`${draft.href}&tab=pi`);
      await expect(page.getByTestId('pi-bindings-bind-row').first()).toBeVisible({ timeout: 60_000 });
      await expect(page.getByTestId('pi-bindings-not-supported')).toHaveCount(0);
      await shot(page, 'year', 1366);
    } finally {
      await page.request.delete(`/api/v1/template-versions/${String(draft.versionId)}`);
    }
  });

  test('PI bindings: N days before month end outside 1…28 — a message, not a silent drop', async ({ page }) => {
    test.slow();
    await signIn(page);
    const draft = await draftTemplate(page.request, 'PerPeriodInstance', false);

    try {
      await page.goto(`${draft.href}&tab=pi`);
      await page.getByTestId('pi-bindings-bind-row').first().click();
      const modal = page.getByTestId('binding-modal');
      await expect(modal).toBeVisible({ timeout: 30_000 });
      await modal.getByTestId('window-preset-monthEnd').click();
      // AC-4 (LOW): right after the choice — not the calendar month boundaries (the table either waits or is already new).
      const start = modal.getByTestId('window-month-end-start');
      await start.fill('45');
      await start.blur();
      await expect(start).toHaveValue('45');
      await expect(start).toHaveAttribute('aria-invalid', 'true');
      await expect(modal).toContainText('28');
      await shot(page, 'days-range', 1366);
      // The two numbers stand on one line whatever the language and the width: also when the label of only one of them takes two lines.
      const end = modal.getByTestId('window-month-end-end');
      for (const width of [120, 170, 220, 260]) {
        const [a, b] = await start.evaluate((input, w) => {
          const fields = [input, document.querySelector('[data-testid="window-month-end-end"]')!].map((i) => i.closest<HTMLElement>('.mantine-NumberInput-root')!);
          for (const field of fields) field.style.width = `${String(w)}px`;
          const label = fields[1]!.querySelector('label')!;
          label.textContent = 'A label so long that it takes two lines or more at any of these widths of a field';

          return fields.map((field) => field.querySelector('input')!.getBoundingClientRect().top);
        }, width);
        expect(Math.abs((a ?? 0) - (b ?? 0)), `the inputs at ${String(width)} px`).toBeLessThanOrEqual(1);
      }
      await expect(end).toBeVisible();
    } finally {
      await page.request.delete(`/api/v1/template-versions/${String(draft.versionId)}`);
    }
  });
  test('PI bindings: document — grid mark, "Where does this value come from", manual value and restore to PI', async ({ page }) => {
    test.slow();
    await page.setViewportSize({ width: 1366, height: 768 });
    await signIn(page);
    const doc = await boundDocument(page.request);

    await page.goto(`/documents/${String(doc.documentId)}?periodKey=${String(doc.periodKey)}`);
    await expect(page.locator('revo-grid:visible').first()).toBeVisible({ timeout: 60_000 });
    const bound = await cellUnder(page, doc.boundHeader);
    const plain = await cellUnder(page, doc.plainHeader);

    // The PI mark is only on the bound cell; value, aggregation and time are words in `title`.
    await expect(bound).toHaveClass(/ecr-cell-pi/, { timeout: 30_000 });
    await expect(bound).toHaveAttribute('title', /650/);
    await expect(plain).not.toHaveClass(/ecr-cell-pi/);
    await shot(page, 'doc-marker', 1366);

    // "Where does this value come from": the binding block with the tag and window, PI value 650.
    await bound.click();
    await page.locator('[data-inspector-triggers]').getByRole('button', { name: /History/i }).click();
    const aside = page.getByRole('complementary');
    await aside.getByRole('tab').nth(2).click();
    const block = aside.locator(`[data-cell-binding="${String(doc.bindingId)}"]`);
    await expect(block).toBeVisible({ timeout: 30_000 });
    await expect(block.locator('[data-cell-binding-pi]')).toHaveText(/^650(\.0+)?/);
    await expect(block.locator('[data-cell-binding-override]')).toHaveCount(0);
    await shot(page, 'doc-source', 1366);

    // A manual value instead of PI: the reason is required, the manual mark, the server stored 700 and the mark.
    await bound.click();
    await page.waitForTimeout(200);
    await page.keyboard.type('700');
    await page.keyboard.press('Enter');
    const reason = page.locator('textarea[data-formula-override-reason]');
    await expect(reason, 'reason dialog').toBeVisible({ timeout: 10_000 });
    await reason.fill('Meter replaced on site');
    await page.locator('[data-formula-override-save]').click();
    await expect(reason).toBeHidden();
    await expect(bound).toHaveAttribute('data-formula-manual', 'true', { timeout: 15_000 });
    await expect(bound).toHaveClass(/ecr-cell-pi/);
    await expect
      .poll(async () => (await slice(page.request, doc)).rows[0]?.cells[doc.boundCode], { timeout: 30_000 })
      .toMatch(/^700(\.0+)?$/);

    // Restore the value from PI: the manual mark disappears, the binding stays.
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

/** Own template draft: a table with row R1 and 12 month columns; `year` gives the "year" layout. */
async function draftTemplate(request: APIRequestContext, layoutKind: string, year: boolean): Promise<Draft> {
  const stamp = `${String(Date.now())}${String(Math.floor(Math.random() * 1000))}`;
  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2EPib${stamp}`, nameL10n: { en: `E2E PI bindings ${stamp}` } } }),
    'template',
  );
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, {
      data: { versionNumber: '1.0.0.0', cloneFromVersionId: null },
    }),
    'version',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  if (year) await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'year layout');
  await ok(
    await request.put(`${base}/sheets/S1`, {
      data: { nameL10n: { en: 'Sheet 1' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null },
    }),
    'sheet',
  );
  const table = await ok<{ id: number }>(
    await request.put(`${base}/sheets/S1/tables/T1`, {
      data: {
        nameL10n: { en: 'Flares' },
        ordinal: 0,
        layoutKind,
        rowMode: 'Fixed',
        maxDynamicRows: null,
      },
    }),
    'table',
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
      `column M${String(m)}`,
    );
  }
  // The tab offers "Bind to PI" on the rows of the template, so the year layout has one too.
  await ok(
    await request.put(`${base}/tables/${String(table.id)}/rows/R1`, {
      data: { labelL10n: { en: 'Flare 1' }, ordinal: 1, rowKind: 'Item', parentRowKey: null, isReadOnly: false },
    }),
    'row',
  );

  return {
    versionId: version.versionId,
    tableId: table.id,
    href: `/admin/templates/${String(template.templateId)}/versions/${String(version.versionId)}?node=t:${String(table.id)}`,
  };
}

/** The entity label in the dialog's picker — as the client builds it (`displayName ?? code · dataSourceCode`). */
async function entityLabel(request: APIRequestContext): Promise<string> {
  const sources = await ok<{ id: number; code: string; displayName: string | null; dataSourceCode: string }[]>(
    await request.get('/api/v1/sources'),
    'entities',
  );
  const entity = sources.find((s) => s.id === Number(EntityId));
  expect(entity, `entity ${EntityId}`).toBeDefined();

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
  /** Column header in the grid (`headerL10n`) used to find the cell: the viewport index does not match the slice order. */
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
    'slice',
  );
}

/**
 * Cell of row 0 under the column header. ⚠ `aria-colindex` (global), not `data-rgcol` (per viewport): the row label
 * is pinned in a separate viewport, so a "+1 for the label" offset pointed at the next month (CI 50483228068) — as numberFormat.spec.ts.
 */
async function cellUnder(page: Page, header: RegExp): Promise<Locator> {
  const head = page.locator('revo-grid revogr-header .rgHeaderCell').filter({ hasText: header }).first();
  await expect(head, `header ${String(header)}`).toBeVisible({ timeout: 60_000 });
  const index = await head.getAttribute('aria-colindex');
  expect(index, `aria-colindex of header ${String(header)}`).not.toBeNull();

  return page.locator(`revo-grid revogr-data[type="rgRow"] .rgCell[data-rgrow="0"][aria-colindex="${index ?? ''}"]`).first();
}

/** Publishes the draft and binds row R1 (all months M1–M12) to the stand's tag — as an administrator on live. */
async function bindPublished(request: APIRequestContext, draft: Draft): Promise<{ bindings: { id: number; columnCode: string }[] }> {
  const base = `/api/v1/template-versions/${String(draft.versionId)}`;
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: PI bindings' } }), 'publish');

  const months = await ok<{ sheets: { tables: { id: number; columns: { id: number; code: string }[] }[] }[] }>(
    await request.get(`${base}/structure`),
    'structure',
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
    'row binding',
  );
}

/**
 * Own published template (row R1 + 12 month columns) → the row bound to the stand's tag → project, document →
 * PI value 650 for the bound cell of an open month (`tools/e2e/pi-cell-binding-value.sql`, as the sync puts it).
 */
async function boundDocument(request: APIRequestContext): Promise<BoundDocument> {
  const draft = await draftTemplate(request, 'PerPeriodInstance', false);
  const base = `/api/v1/template-versions/${String(draft.versionId)}`;
  // A column without a binding — to check "the mark only on the bound cell".
  await ok(
    await request.put(`${base}/tables/${String(draft.tableId)}/columns/Q`, {
      data: {
        headerL10n: { en: 'Quantity' }, ordinal: 0, dataType: 'Decimal', isRequired: false, isReadOnly: false, isHidden: false,
        precision: 18, scale: 2, defaultValue: null, displayFormat: null, lookupFilter: null, lookupRegistryDefId: null,
        styleId: null, unitId: null,
      },
    }),
    'column Q',
  );
  const created = await bindPublished(request, draft);

  // Own period policy and a wide project window: January of last year is open (as columnHeaderBadge.spec.ts) —
  // the stand's standard policy kept the chosen month locked ("The period is locked").
  const stamp = String(Date.now());
  const year = new Date().getUTCFullYear() - 1;
  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', {
      data: { code: `E2EPib${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 },
    }),
    'period policy',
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
    'project',
  );
  await ok(
    await request.put(`/api/v1/projects/${String(project.projectId)}/window`, { data: { offsetDays: 3600, reason: 'e2e: wide project window' } }),
    'project window',
  );
  await ok(await request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'project activation');
  const structure = await ok<{ sheets: { id: number }[] }>(await request.get(`${base}/structure`), 'structure');
  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', {
      data: { projectId: project.projectId, sheetDefIds: structure.sheets.map((s) => s.id), templateVersionId: draft.versionId },
    }),
    'document',
  );
  const periodKey = year * 100 + 1;
  const tables = await ok<{ tableInstanceId: number }[]>(
    await request.get(`/api/v1/documents/${String(document.documentId)}/tables?periodKey=${String(periodKey)}`),
    'tables',
  );
  const tableInstanceId = tables[0]?.tableInstanceId ?? 0;

  // The visible bound cell of the slice — the one the grid shows (the server decides the slice's month columns).
  const before = await slice(request, { documentId: document.documentId, tableInstanceId });
  const visible = before.columns.map((c) => c.code);
  const boundCode = Object.keys(before.sourceCells ?? {})
    .filter((key) => key.startsWith('R1:'))
    .map((key) => key.slice(3))
    .find((code) => visible.includes(code));
  expect(boundCode, `bound visible cell: ${JSON.stringify(before.sourceCells)}`).toBeDefined();
  const bindingId = created.bindings.find((b) => b.columnCode === boundCode)?.id ?? 0;
  expect(bindingId).toBeGreaterThan(0);
  const seeded = seedPiValue(bindingId, tableInstanceId, before.periodKey, 650);

  // The PI value reached the slice (the same API the grid reads) — otherwise name exactly what did not match.
  await expect
    .poll(async () => (await slice(request, { documentId: document.documentId, tableInstanceId })).sourceCells?.[`R1:${boundCode!}`]?.piValue ?? null, {
      timeout: 30_000,
      message: `PI value in the slice: instance ${String(tableInstanceId)}, period ${String(before.periodKey)}, binding ${String(bindingId)}; sqlcmd: ${seeded}`,
    })
    .toMatch(/^650(\.0+)?$/);

  expect(visible, 'column without a binding').toContain('Q');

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
    throw new Error(`sqlcmd (PI value): ${failure.stdout ?? ''} ${failure.stderr ?? ''}`);
  }
}

function escapeRegExp(text: string): string {
  return text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

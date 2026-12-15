import { randomBytes } from 'node:crypto';
import { expect, test, type APIRequestContext, type APIResponse, type Browser, type BrowserContext, type Page, type TestInfo } from '@playwright/test';
import { headClipped } from './headFit';

/**
 * ✎ fx-issues-counters-1215 (людина, live b74, P1-V9-0001) на РЕАЛЬНОМУ стенді (workflow `e2e-stand`, grep `issuesCounters`):
 * форма випадку людини — документ «рік», на активному аркуші місяць ПОДАНО й проблем 0, а на іншому аркуші документа є
 * помилки (обов'язкова колонка шаблону порожня; в одній комірці — текст із самих пробілів, який тепер теж «порожньо»).
 *
 * Перевіряє (AC-0/AC-2/AC-3): тост «Validate» називає обидві області й не каже «немає помилок»; «!» шапки — кнопка з тим
 * самим числом, що й тост, з підказкою, і веде в Issues; порожній «This sheet» пояснює подання місяця і веде до решти
 * документа. Інший аркуш (не поданий, з обов'язковою колонкою) — «This sheet» показує свої пункти, без примітки про подання.
 * Знімки 1366 і 1600 — у `test-results` (артефакт `e2e-stand-report-*`).
 *
 * ⛔ Без стенда файл ПАДАЄ (вхід/запити до API), а не пропускається (honesty-guard).
 */
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

function column(ordinal: number, header: string, dataType: 'String' | 'Decimal', month: number | null, isRequired: boolean): Record<string, unknown> {
  return {
    headerL10n: { en: header },
    ordinal,
    dataType,
    isRequired,
    isReadOnly: false,
    isHidden: false,
    precision: dataType === 'Decimal' ? 18 : null,
    scale: dataType === 'Decimal' ? 2 : null,
    defaultValue: null,
    displayFormat: null,
    lookupFilter: null,
    lookupRegistryDefId: null,
    styleId: null,
    unitId: null,
    ...(month === null ? {} : { isMonthColumn: true, monthNumber: month }),
  };
}

interface Slice {
  tableInstanceId: number;
  periodKey: number;
  rows: { rowKey: string; rowVersion: string }[];
}

interface Arranged {
  readonly documentId: number;
  readonly january: number;
}

async function arrange(request: APIRequestContext): Promise<Arranged> {
  const stamp = `${String(Date.now())}${randomBytes(2).toString('hex')}`;
  const year = new Date().getUTCFullYear() - 1;

  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2EIssC${stamp}`, nameL10n: { en: `E2E issues counters ${stamp}` } } }),
    'шаблон',
  );
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }),
    'версія',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'розкладка «рік»');
  // S1 — аркуш людини (без обов'язкових колонок, місяць буде подано); S2 — інший аркуш з обов'язковою колонкою шаблону.
  for (const [sheet, name, ordinal, required] of [
    ['S1', 'Equipment sheet', 1, false],
    ['S2', 'Water sheet', 2, true],
  ] as const) {
    await ok(
      await request.put(`${base}/sheets/${sheet}`, { data: { nameL10n: { en: name }, ordinal, isMandatory: true, isVisible: true, sheetGroup: null } }),
      `аркуш ${sheet}`,
    );
    const table = await ok<{ id: number }>(
      await request.put(`${base}/sheets/${sheet}/tables/T${sheet}`, {
        data: { nameL10n: { en: `${name} table` }, ordinal: 0, layoutKind: 'MonthsInColumns', rowMode: 'Dynamic', maxDynamicRows: 20 },
      }),
      `таблиця ${sheet}`,
    );
    const columns: [string, Record<string, unknown>][] = [
      ['NAME', column(0, `${sheet} description`, 'String', null, required)],
      ...Array.from({ length: 12 }, (_, i): [string, Record<string, unknown>] => [
        `M${String(i + 1).padStart(2, '0')}`,
        column(i + 1, `Month ${String(i + 1).padStart(2, '0')}`, 'Decimal', i + 1, false),
      ]),
    ];
    for (const [code, body] of columns) {
      await ok(await request.put(`${base}/tables/${String(table.id)}/columns/${code}`, { data: body }), `стовпець ${sheet}.${code}`);
    }
    // Обов'язкова колонка шаблону без правила не публікується (ECR-TMPL-4225): активне правило всієї таблиці накриває її.
    if (required) {
      await ok(
        await request.put(`${base}/tables/${String(table.id)}/validation-rules/NAME_NOT_NEGATIVE_M01`, {
          data: { columnDefId: null, expression: '[M01] >= 0', isActive: true, messageL10n: { en: 'January must not be negative' }, scope: 1, severity: 'Warning' },
        }),
        `правило ${sheet}`,
      );
    }
  }
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: issues counters' } }), 'публікація');

  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', {
      data: { code: `E2EIssCP${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 },
    }),
    'політика періодів',
  );
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy',
        code: `E2EIssCPrj${stamp}`, nameL10n: { en: `E2E issues counters ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
        templateVersionId: version.versionId, periodPolicyId: policy.id, year,
      },
    }),
    'проєкт',
  );
  await ok(
    await request.put(`/api/v1/projects/${String(project.projectId)}/window`, { data: { offsetDays: 3600, reason: 'e2e: wide project window' } }),
    'вікно проєкту',
  );
  await ok(await request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'активація');

  const structure = await ok<{ sheets: { id: number; code: string }[] }>(await request.get(`${base}/structure`), 'структура');
  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', {
      data: { projectId: project.projectId, sheetDefIds: structure.sheets.map((s) => s.id), templateVersionId: version.versionId },
    }),
    'документ',
  );
  const documentUrl = `/api/v1/documents/${String(document.documentId)}`;
  const january = year * 100 + 1;
  let waterInstance = 0;
  for (let m = 1; m <= 12; m += 1) {
    const tables = await ok<{ tableInstanceId: number; sheetCode: string }[]>(
      await request.get(`${documentUrl}/tables?periodKey=${String(year * 100 + m)}`),
      `таблиці ${String(m)}`,
    );
    if (m === 1) waterInstance = tables.find((t) => t.sheetCode === 'S2')?.tableInstanceId ?? 0;
  }
  expect(waterInstance, 'екземпляр таблиці S2 за січень').toBeGreaterThan(0);

  // Два рядки S2 без опису (обов'язкова колонка): один порожній, у другому опис — самі пробіли (тепер теж «порожньо»).
  await ok(await request.post(`${documentUrl}/rows`, { data: { tableInstanceId: waterInstance, rowKey: null } }), 'рядок S2 #1');
  await ok(await request.post(`${documentUrl}/rows`, { data: { tableInstanceId: waterInstance, rowKey: null } }), 'рядок S2 #2');
  const slice = await ok<Slice>(await request.get(`${documentUrl}/tables/${String(waterInstance)}`), 'зріз S2');
  const [emptyRow, blankRow] = slice.rows;
  if (emptyRow === undefined || blankRow === undefined) throw new Error('у зрізі S2 немає двох рядків');
  await ok(
    await request.patch(`${documentUrl}/cells`, {
      data: {
        tableInstanceId: slice.tableInstanceId,
        periodKey: slice.periodKey,
        origin: 'UserEdit',
        rows: [
          { rowKey: emptyRow.rowKey, baseVersion: emptyRow.rowVersion, cells: [{ columnCode: 'M01', value: 1 }] },
          { rowKey: blankRow.rowKey, baseVersion: blankRow.rowVersion, cells: [{ columnCode: 'NAME', value: '   ' }, { columnCode: 'M01', value: 5 }] },
        ],
      },
    }),
    'PATCH S2: опис із пробілів',
  );

  // Січень аркуша людини (S1) — подано.
  const equipment = structure.sheets.find((s) => s.code === 'S1')?.id ?? 0;
  // Після PATCH іде тихий перерахунок: подання до його кінця — 422 ECR-SUB-4221; повтор до 90 с.
  await expect
    .poll(
      async () => {
        const submit = await request.post(`${documentUrl}/submit`, { data: { sheetDefId: equipment, periodKey: january, acknowledgeWarnings: true } });
        const body = await submit.text();
        if (submit.status() === 422 && body.includes('ECR-SUB-4221')) return 'recalculating';
        return `${String(submit.status())} ${body.slice(0, 300)}`;
      },
      { message: 'подання S1 за січень', timeout: 90_000, intervals: [3_000] },
    )
    .toBe('204 ');

  return { documentId: document.documentId, january };
}

async function signedIn(browser: Browser): Promise<BrowserContext> {
  const context = await browser.newContext();
  const login = await context.request.post('/api/v1/login/local', { data: { userName: Admin.userName, password: Admin.password } });
  expect(login.ok(), `вхід ${Admin.userName}: ${String(login.status())}`).toBe(true);

  return context;
}

async function shot(page: Page, info: TestInfo, name: string): Promise<void> {
  await page.screenshot({ path: info.outputPath(`issues-counters-${name}.png`) });
}

/** Перевірка кнопкою «Validate»; повертає число помилок документа з тосту. */
async function validate(page: Page): Promise<number> {
  // Поданий місяць (дії рішення на виду) — «Validate» у меню «More»; чернетка — кнопка на панелі.
  const button = page.getByRole('button', { name: /^(Validate|Перевір)/i }).first();
  const more = page.getByRole('button', { name: /^More/ }).first();
  await expect(button.or(more).first()).toBeVisible({ timeout: 60_000 });
  if (await button.isVisible()) {
    await button.click();
  } else {
    await more.click();
    await page.getByRole('menuitem', { name: /^(Validate|Перевір)/i }).click();
  }
  const toast = page.locator('[data-validation-toast]').first();
  await expect(toast, 'тост перевірки').toBeVisible({ timeout: 60_000 });
  const text = (await toast.textContent()) ?? '';
  const errors = /Document: (\d+) error/.exec(text);
  expect(errors, `тост без області «Document»: ${text}`).not.toBeNull();

  return Number(errors?.[1] ?? 0);
}

test.describe('issuesCounters: один підрахунок Issues з названою областю (fx-issues-counters-1215)', () => {
  test.describe.configure({ mode: 'serial', timeout: 420_000 });

  test('поданий місяць, на аркуші 0, у документі помилки: тост, «!» шапки й Issues узгоджені й пояснені', async ({ browser }, info) => {
    const context = await signedIn(browser);
    try {
      const arranged = await arrange(context.request);
      const page = await context.newPage();
      const aside = page.locator('aside[data-inspector="issues"]');
      const list = aside.locator('[data-inspector-issues-list]');
      let chipClicked = false;

      for (const [width, height] of [[1366, 768], [1600, 900], [1920, 1080]] as const) {
        // 1920 — лише якщо на 1366/1600 рядок заповненості прихований шириною (тоді «!» перевіряється тут).
        if (width === 1920 && chipClicked) break;
        await page.setViewportSize({ width, height });

        // (1) Форма випадку людини: аркуш S1, січень ПОДАНО, на аркуші 0, у документі помилки (S2).
        await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.january)}&sheet=S1`);
        const documentErrors = await validate(page);
        expect(documentErrors, 'у документі є помилки (S2)').toBeGreaterThan(0);
        const toast = page.locator('[data-validation-toast]').first();
        await expect(toast).toHaveAttribute('data-validation-toast', 'document.validation.summaryErrors');
        await expect(toast).toContainText('«Equipment sheet»: 0 error(s)');
        await expect(toast).not.toContainText(/no errors/i);
        // Кнопка Issues — те саме джерело: у документі не менше пунктів, ніж помилок у тості, на аркуші 0.
        const trigger = page.locator('[data-inspector-issues]');
        await expect(trigger).toHaveAttribute('data-inspector-issues-sheet', '0');
        expect(Number(await trigger.getAttribute('data-inspector-issues'))).toBeGreaterThanOrEqual(documentErrors);
        await expect(aside).toBeVisible({ timeout: 15_000 });
        // ux-header-clip-1366-inspector: меню розгорнуте, інспектор відкритий — «Approve», «Dec» і «YEAR …» не під інспектором.
        await page.waitForTimeout(600);
        expect.soft(await headClipped(page), `${String(width)} px: шапка під інспектором`).toEqual([]);
        await shot(page, info, `${String(width)}-toast`);

        // «This sheet» поданого місяця: пояснено, чому порожньо, і скільки лишилось у документі.
        await aside.getByTestId('issues-scope').getByText(/^This sheet/).click();
        await expect(list).toHaveAttribute('data-issues-scope', 'sheet');
        await expect(list.locator('[data-issues-sheet-locked]')).toBeVisible();
        await expect(list.locator('[data-issues-document-still]')).toContainText(`${String(documentErrors)} error(s)`);
        await shot(page, info, `${String(width)}-empty-sheet`);
        await list.locator('[data-issues-show-document]').click();
        await expect(list).toHaveAttribute('data-issues-scope', 'document');
        await expect(list.locator('[data-issue-kind]').first()).toBeVisible({ timeout: 30_000 });
        await shot(page, info, `${String(width)}-issues-document`);

        // (2) AC-U: інший аркуш (місяць не поданий, обов'язкова колонка шаблону): «This sheet» — свої пункти, без примітки;
        // «!» шапки — кнопка з тим самим числом, що тост, з підказкою про обидві області, і веде в Issues.
        await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.january)}&sheet=S2`);
        const otherErrors = await validate(page);
        expect(otherErrors).toBe(documentErrors);
        await expect(page.locator('[data-validation-toast]').first()).toContainText(/«Water sheet»: [1-9]\d* error\(s\)/);
        // «!» стоїть у рядку заповненості шапки; той рядок ховається, коли статусу тісно (< 900 px, ux-typing-1366): закрити
        // інспектор і згорнути меню — як людина на своєму екрані.
        await aside.getByRole('button', { name: 'Close inspector' }).click();
        const collapse = page.getByRole('button', { name: /^Collapse menu/ });
        if (await collapse.isVisible()) await collapse.click();
        const chip = page.getByTestId('sheet-fill-error-dot');
        await expect(chip).toHaveCount(1, { timeout: 30_000 });
        await expect(chip).toHaveAttribute('data-issue-errors', String(documentErrors));
        if (await chip.isVisible()) {
          await expect(chip).toHaveAccessibleName(new RegExp(`${String(documentErrors)} error\\(s\\) in document`));
          // fx-e2e-issues-counters-tooltip-flake (e2e 49591558400): одне наведення під час перекладки шапки (інспектор щойно
          // закрито, меню згорнуто) не завжди відкривало підказку. Чекаємо СТАН (role=tooltip), повторюючи наведення з
          // відведенням миші, а не таймінг одного hover.
          const chipTip = page.getByRole('tooltip').filter({ hasText: /This sheet: [1-9]\d* error\(s\)/ });
          await expect(async () => {
            await page.mouse.move(0, 0);
            await chip.hover();
            await expect(chipTip).toBeVisible({ timeout: 2_000 });
          }, 'підказка «!» називає обидві області').toPass({ timeout: 20_000 });
          await shot(page, info, `${String(width)}-chip`);
          chipClicked = true;
          await chip.click();
        } else {
          // Рядок заповненості прихований шириною (рішення ux-typing-1366) — на цій ширині «!» не показується взагалі.
          info.annotations.push({ type: 'note', description: `${String(width)} px: рядок заповненості прихований шириною` });
          await shot(page, info, `${String(width)}-chip-hidden`);
          await page.locator('[data-inspector-issues]').click();
        }
        await expect(aside).toBeVisible({ timeout: 15_000 });
        // Перемикач областей є лише коли «аркуш» і «документ» різняться; тут усі пункти — на цьому аркуші.
        const sheetScope = aside.getByTestId('issues-scope').getByText(/^This sheet/);
        if (await sheetScope.isVisible()) await sheetScope.click();
        await expect(list.locator('[data-issue-kind]').first()).toBeVisible({ timeout: 30_000 });
        await expect(list.locator('[data-issues-sheet-locked]')).toHaveCount(0);
        await shot(page, info, `${String(width)}-other-sheet`);
      }
      expect(chipClicked, '«!» шапки видно й натиснуто хоча б на одній ширині').toBe(true);
    } finally {
      await context.close();
    }
  });
});

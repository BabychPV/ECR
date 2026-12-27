import { randomBytes } from 'node:crypto';
import { expect, test, type APIRequestContext, type APIResponse, type Browser, type BrowserContext } from '@playwright/test';
import { chooseSubmitPeriod, submitAndConfirm } from './submitPeriod';

/**
 * ✎ submitted-months AC-2/AC-3 (card `integ-submitted-months-view`) на РЕАЛЬНОМУ стенді (`tools/e2e-stand.ps1 -Grep
 * submittedMonthsView`, workflow `e2e-stand`) — два браузерні контексти одного користувача, документ «рік»
 * (`YearWithMonthColumns`, минулий рік: усі місяці відкриті):
 *  - AC-2: місяці за станами (✎ doc-header-redesign: смужка шапки, стан у aria-label), а не один якір;
 *  - AC-3: інше вікно подало місяць раніше — друге вікно, натиснувши «Подати», бачить «This month is already
 *    submitted» (не «Only a draft or rejected sheet…»), а рядок стану сам показує новий місяць; ще один місяць,
 *    поданий у чужому вікні, з'являється в рядку без дій (опитування станів усіх місяців, до ~30 с).
 *
 * ⚠ Написано без локального прогону (стенда на машині автора немає): перший живий прогін — CI.
 */
const Admin = { userName: 'e2e-admin', password: 'E2E-Adm1n-Work-2026!' };
const MonthHeader = (m: number): string => `Month ${String(m).padStart(2, '0')}`;

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

function column(ordinal: number, header: string, dataType: 'String' | 'Decimal', month: number | null): Record<string, unknown> {
  return {
    headerL10n: { en: header },
    ordinal,
    dataType,
    isRequired: false,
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

interface Arranged {
  readonly documentId: number;
  readonly anchor: number;
  readonly sheetDefId: number;
}

async function arrange(request: APIRequestContext): Promise<Arranged> {
  const stamp = `${String(Date.now())}${randomBytes(2).toString('hex')}`;
  const year = new Date().getUTCFullYear() - 1;

  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2ESubM${stamp}`, nameL10n: { en: `E2E submitted months ${stamp}` } } }),
    'шаблон',
  );
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }),
    'версія',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'розкладка «рік»');
  await ok(
    await request.put(`${base}/sheets/S1`, { data: { nameL10n: { en: 'Year sheet' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }),
    'аркуш S1',
  );
  const table = await ok<{ id: number }>(
    await request.put(`${base}/sheets/S1/tables/T1`, {
      data: { nameL10n: { en: 'Year table' }, ordinal: 0, layoutKind: 'MonthsInColumns', rowMode: 'Dynamic', maxDynamicRows: 20 },
    }),
    'таблиця T1',
  );
  const columns: [string, Record<string, unknown>][] = [
    ['NAME', column(0, 'T1 name', 'String', null)],
    ...Array.from({ length: 12 }, (_, i): [string, Record<string, unknown>] => [
      `M${String(i + 1).padStart(2, '0')}`,
      column(i + 1, MonthHeader(i + 1), 'Decimal', i + 1),
    ]),
  ];
  for (const [code, body] of columns) {
    await ok(await request.put(`${base}/tables/${String(table.id)}/columns/${code}`, { data: body }), `стовпець T1.${code}`);
  }
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: подані місяці документа «рік»' } }), 'публікація');

  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', {
      data: { code: `E2ESubMP${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 },
    }),
    'політика періодів',
  );
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy',
        code: `E2ESubMPrj${stamp}`, nameL10n: { en: `E2E submitted months ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
        templateVersionId: version.versionId, periodPolicyId: policy.id, year,
      },
    }),
    'проєкт',
  );
  // ✎ project-window (рішення 13.12): новий проєкт успадковує системне вікно (45 днів) — «year grace» політики на нього не
  // діє; широке вікно для минулого року задає дія «вікно проєкту».
  await ok(
    await request.put(`/api/v1/projects/${String(project.projectId)}/window`, { data: { offsetDays: 3600, reason: 'e2e: wide project window' } }),
    'вікно проєкту',
  );
  await ok(await request.post(`/api/v1/projects/${String(project.projectId)}/activate`), 'активація');

  const structure = await ok<{ sheets: { id: number; code: string }[] }>(await request.get(`${base}/structure`), 'структура');
  const sheetDefId = structure.sheets.find((s) => s.code === 'S1')?.id ?? 0;
  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', {
      data: { projectId: project.projectId, sheetDefIds: structure.sheets.map((s) => s.id), templateVersionId: version.versionId },
    }),
    'документ',
  );
  // Екземпляри всіх місяців (власники місячних колонок мають існувати).
  for (let m = 1; m <= 12; m += 1) {
    await ok(await request.get(`/api/v1/documents/${String(document.documentId)}/tables?periodKey=${String(year * 100 + m)}`), `таблиці ${String(m)}`);
  }

  return { documentId: document.documentId, anchor: year * 100 + 1, sheetDefId };
}

async function signedIn(browser: Browser): Promise<BrowserContext> {
  const context = await browser.newContext();
  const login = await context.request.post('/api/v1/login/local', { data: { userName: Admin.userName, password: Admin.password } });
  expect(login.ok(), `вхід ${Admin.userName}: ${String(login.status())}`).toBe(true);

  return context;
}

test.describe('submittedMonthsView: місяці за станами й подання в іншому вікні (AC-2, AC-3)', () => {
  test.describe.configure({ mode: 'serial', timeout: 300_000 });

  test('рядок стану називає місяці; чуже подання: «уже подано» і стани без F5', async ({ browser }) => {
    const windowA = await signedIn(browser);
    const windowB = await signedIn(browser);

    try {
      const arranged = await arrange(windowA.request);
      const submitMonth = async (month: number): Promise<void> => {
        await ok(
          await windowA.request.post(`/api/v1/documents/${String(arranged.documentId)}/submit`, {
            data: { sheetDefId: arranged.sheetDefId, periodKey: Math.trunc(arranged.anchor / 100) * 100 + month },
          }),
          `подання місяця ${String(month)}`,
        );
      };

      // Січень–березень подано (вікно А) — стани місяців, а не один якір.
      for (const month of [1, 2, 3]) await submitMonth(month);

      const page = await windowB.newPage();
      await page.setViewportSize({ width: 1920, height: 1080 });
      await page.goto(`/documents/${String(arranged.documentId)}?periodKey=${String(arranged.anchor)}`);
      // ✎ doc-header-redesign: стани місяців — смужка шапки (стан словом в aria-label кожного місяця), а не рядок-зведення.
      const strip = page.getByTestId('document-month-strip');
      const statesOf = async (): Promise<string> =>
        (await strip.locator('[data-action-month]').evaluateAll((items) => items.map((item) => item.getAttribute('data-month-status') ?? '?'))).join(',');
      const expected = (submitted: number): string => Array.from({ length: 12 }, (_, i) => (i < submitted ? 'Submitted' : 'Draft')).join(',');
      await expect.poll(statesOf, { message: 'смужка місяців за станами', timeout: 90_000 }).toBe(expected(3));
      await expect(strip.locator(`[data-action-month="${String(Math.trunc(arranged.anchor / 100) * 100 + 1)}"]`)).toHaveAttribute(
        'aria-label',
        /January \d{4} — Submitted/,
      );

      // AC-3: поки вікно B показує «квітень — чернетка», вікно А подає квітень.
      // ✎ P-1204-ACTION-BAR-A: дії — лише над ВИБРАНИМ місяцем (за замовчуванням — найстаріший, що чекає: квітень уже
      // найранішій чернетка, але вибір робимо явно через меню місяців, як оператор).
      const submit = await chooseSubmitPeriod(page, Math.trunc(arranged.anchor / 100) * 100 + 4);
      await submitMonth(4);

      await submitAndConfirm(page, submit);
      await expect(page.getByText('This period is already submitted', { exact: false }).first(), 'зрозуміла відмова').toBeVisible({ timeout: 30_000 });
      await expect(page.getByText(/Only a draft or rejected sheet/)).toHaveCount(0);
      // Без F5: смужка показує і квітень.
      await expect.poll(statesOf, { timeout: 30_000 }).toBe(expected(4));

      // Місяць, поданий у чужому вікні, з'являється в смужці й без жодної дії (опитування станів усіх місяців, 30 с).
      await submitMonth(5);
      await expect.poll(statesOf, { timeout: 75_000 }).toBe(expected(5));
    } finally {
      await windowA.close();
      await windowB.close();
    }
  });
});

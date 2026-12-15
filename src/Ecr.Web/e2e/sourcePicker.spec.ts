import { expect, test, type APIResponse, type Locator, type Page } from '@playwright/test';
import { signIn } from './multiSheet';

/**
 * hse400-direct-ref AC-15 (людина 30.11: «через селект в редакторі») на живому стенді: у редакторі формул і в редакторі
 * скриптів `DOCVALUE('…', '…', '…')` набирається ВИБОРОМ — шаблон → таблиця → рядок — з того, що віддає сервер
 * (`GET /expressions/metadata`, `sources`), і сервер приймає обране та називає чужу таблицю.
 *
 * ⚠ Фікстура через публічний API: шаблон «один документ на проєкт» (B151) з таблицею потоку HSE400 (`FG_Internal`) і двома
 * рядками. Код одноразовий, документа немає: перевіряється вибір, а не число (число — SourceDocument*Tests і репетиція).
 * ⛔ Без стенда файл ПАДАЄ (`e2e/globalSetup.ts`), пропуск — лише під `ECR_E2E_OPTIONAL`.
 */
const PeriodKey = process.env['ECR_E2E_PERIOD'] ?? '';
const Stamp = Date.now().toString(36).toUpperCase().slice(-6);
const SourceCode = `E2ESRC${Stamp}`;
const Table = 'FG_Internal';
const Row = 'CO2';

test.describe.configure({ mode: 'serial', timeout: 240_000 });

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);
  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

/** Шаблон-джерело: один документ на проєкт, таблиця FG_Internal з рядками CO2 і Methane, опублікований. */
async function createSource(page: Page): Promise<void> {
  const template = await ok<{ templateId: number }>(
    await page.request.post('/api/v1/templates', { data: { code: SourceCode, nameL10n: { en: `E2E source ${Stamp}` } } }),
    'шаблон-джерело',
  );
  const version = await ok<{ versionId: number }>(
    await page.request.post(`/api/v1/templates/${String(template.templateId)}/versions`, {
      data: { versionNumber: '1.0.0.0', cloneFromVersionId: null },
    }),
    'версія джерела',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(
    await page.request.put(`${base}/sheets/Gas`, {
      data: { nameL10n: { en: 'Gas' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null },
    }),
    'аркуш',
  );
  const table = await ok<{ id: number }>(
    await page.request.put(`${base}/sheets/Gas/tables/${Table}`, {
      data: { nameL10n: { en: 'Fuel gas' }, ordinal: 0, layoutKind: 'PerPeriodInstance', rowMode: 'Fixed', maxDynamicRows: null },
    }),
    'таблиця',
  );
  await ok(
    await page.request.put(`${base}/tables/${String(table.id)}/columns/V`, {
      data: {
        headerL10n: { en: 'Value' },
        ordinal: 0,
        dataType: 'Decimal',
        isRequired: false,
        isReadOnly: false,
        isHidden: false,
        precision: null,
        scale: null,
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
  // ✎ fx-e2e-main-regress-1215 (#1233, no-hardcode PR4): шаблон-джерело DOCVALUE визначають МІСЯЧНІ колонки таблиці (дані
  // шаблону, SourceLinks.ReadableTableIds), а не код `FG_Internal` зі списку потоків — без них сервер джерела не перелічує.
  for (let month = 1; month <= 12; month += 1) {
    const code = `M${String(month).padStart(2, '0')}`;
    await ok(
      await page.request.put(`${base}/tables/${String(table.id)}/columns/${code}`, {
        data: {
          headerL10n: { en: code },
          ordinal: month,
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
          monthNumber: month,
        },
      }),
      `місячна колонка ${code}`,
    );
  }
  for (const [ordinal, code] of [Row, 'Methane'].entries()) {
    await ok(
      await page.request.put(`${base}/tables/${String(table.id)}/rows/${code}`, {
        data: { labelL10n: { en: code }, ordinal: ordinal + 1, rowKind: 'Item', parentRowKey: null, isReadOnly: false },
      }),
      `рядок ${code}`,
    );
  }
  await ok(await page.request.post(`${base}/publish`, { data: { reason: 'e2e: source picker' } }), 'публікація джерела');
  const card = await page.request.put(`/api/v1/templates/${String(template.templateId)}/document-policy`, {
    data: { singleDocumentPerProject: true },
  });
  await ok(card, 'один документ на проєкт');
}

function suggestion(page: Page, label: string): Locator {
  return page.locator('.suggest-widget .monaco-list-row').filter({ hasText: label }).first();
}

/** Набирає `DOCVALUE(` і тричі ОБИРАЄ з переліку; коди цілком з клавіатури не набираються ніде. */
async function pick(page: Page, quote: string): Promise<void> {
  const editor = page.locator('.monaco-editor').first();
  await expect(editor).toBeVisible({ timeout: 60_000 });
  await editor.click();
  await page.keyboard.press('Control+End');
  await page.keyboard.type('DOCVALUE(', { delay: 20 });
  const steps: readonly [string, string][] = [
    [SourceCode, SourceCode.slice(0, 4)],
    [Table, 'FG'],
    [Row, 'C'],
  ];
  for (const [index, [label, typed]] of steps.entries()) {
    await page.keyboard.type(index === 0 ? quote : `, ${quote}`, { delay: 20 });
    await page.keyboard.type(typed, { delay: 40 });
    await page.keyboard.press('Control+Space');
    await expect(suggestion(page, label), `вибору ${label} немає`).toBeVisible({ timeout: 30_000 });
    await suggestion(page, label).click();

    // Автозакриття лапок лишає курсор перед закритою лапкою: переступити її.
    await page.keyboard.press('ArrowRight');
  }
}

async function text(page: Page): Promise<string> {
  return (await page.locator('.monaco-editor .view-lines').first().innerText()).replace(/\u00a0/g, ' ');
}

test.describe('Вибір значення документа-джерела (hse400-direct-ref, AC-15)', () => {
  test.skip(PeriodKey === '', 'ECR_E2E_OPTIONAL: стенда немає, перевіряти нічого. Стенд: tools/e2e-stand.ps1.');

  test.beforeEach(async ({ page }) => {
    await signIn(page);
  });

  test('сервер перелічує шаблон-джерело з таблицею й рядками', async ({ page }) => {
    await createSource(page);
    const metadata = await ok<{ sources: { code: string; tables: { code: string; rows: string[] }[] }[] }>(
      await page.request.get('/api/v1/expressions/metadata?dialect=Template'),
      'метадані виразів',
    );
    const source = metadata.sources.find((item) => item.code === SourceCode);
    expect(source?.tables.map((item) => item.code)).toEqual([Table]);
    expect(source?.tables[0]?.rows).toContain(Row);
  });

  test('редактор скрипта: той самий вибір у лапках скрипта', async ({ page, browser }) => {
    // Методолог — окремий користувач (як у methodologyScript.spec.ts): адміністратор стенда прав Calculation.* не має.
    const editor = {
      userName: `e2e-dv-${Stamp.toLowerCase()}`,
      issued: 'E2E-D1rect-2026!',
      password: 'E2E-D1rect-Work-2026!',
      role: `E2EDV${Stamp}`,
    };
    await ok(
      await page.request.post('/api/v1/roles', {
        data: {
          code: editor.role,
          nameL10n: { en: 'E2E direct value editor' },
          permissionCodes: ['Calculation.View', 'Calculation.EditFormula', 'Template.View'],
        },
      }),
      'роль методолога',
    );
    await ok(
      await page.request.post('/api/v1/users', {
        data: {
          userName: editor.userName,
          provider: 'Local',
          sid: null,
          displayName: 'E2E direct value editor',
          initialPassword: editor.issued,
          roleCodes: [editor.role],
        },
      }),
      'користувач-методолог',
    );
    const first = await browser.newContext();
    await ok(
      await first.request.post('/api/v1/login/local', { data: { userName: editor.userName, password: editor.issued } }),
      'перший вхід методолога',
    );
    await ok(
      await first.request.post('/api/v1/auth/change-password', {
        data: { currentPassword: editor.issued, newPassword: editor.password },
      }),
      'пароль методолога',
    );
    await first.close();

    const context = await browser.newContext();
    try {
      await ok(
        await context.request.post('/api/v1/login/local', { data: { userName: editor.userName, password: editor.password } }),
        'вхід методолога',
      );
      const methodology = await ok<{ id: number }>(
        await context.request.post('/api/v1/methodologies', {
          data: { code: `E2EDV_${Stamp}`, group: null, kind: 'DataDriven', nameL10n: { en: `E2E direct value ${Stamp}` } },
        }),
        'методологія',
      );
      const version = await ok<{ id: number }>(
        await context.request.post(`/api/v1/methodologies/${String(methodology.id)}/versions`, {
          data: { versionNumber: 'V1', copyFromVersionId: null, level: 'Configuration', engine: 'Script' },
        }),
        'версія-скрипт',
      );
      const own = await context.newPage();
      await own.goto(`/admin/methodologies/${String(methodology.id)}/versions/${String(version.id)}/script`);
      const script = own.locator('.monaco-editor').first();
      await expect(script).toBeVisible({ timeout: 60_000 });
      await script.click();
      await own.keyboard.press('Control+A');
      await own.keyboard.type('var X = ', { delay: 20 });
      await pick(own, '"');
      expect(await text(own)).toContain(`DOCVALUE("${SourceCode}", "${Table}", "${Row}"`);
      expect((await text(own)).replaceAll(SourceCode, '')).not.toMatch(/period\.|20\d\d/);
    } finally {
      await context.close();
    }
  });
});
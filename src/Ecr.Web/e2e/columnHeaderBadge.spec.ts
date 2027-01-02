import { mkdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { expect, test, type APIRequestContext, type APIResponse, type Page } from '@playwright/test';
import { signIn } from './multiSheet';

/**
 * ✎ fx-col-header-badge-clip (дефект людини на live b76, документ 96, аркуш 3.00, 1366 px, Dark): у заголовку колонки
 * «Description of equipment * (1)» лічильник порожніх обов'язкових комірок біля зірочки обрізаний — другий рядок назви
 * зрізаний знизу, число не читається.
 *
 * Правило для БУДЬ-ЯКОГО заголовка (будь-який шаблон, довга назва, зірочка, лічильник на 1–3 цифри): лічильник видно
 * ПОВНІСТЮ — його рамка всередині комірки шапки й усіх предків, що обрізають; число не обрізане; назва переноситься
 * або скорочується трикрапкою, але лічильник не ховає; висота шапки та сама. Жодних назв/кодів колонок у перевірці:
 * заголовки й лічильники беруться з DOM.
 *
 * ⚠ Фікстура через API (як `requiredInputsBanner.spec.ts`, але без методологій): колонки шаблону `isRequired`, у
 * `needsInput.ts` порожня комірка обов'язкової колонки в рядку зі значенням — `block`, а кількість таких = лічильник
 * шапки. 123 рядки: колонка 1 порожня в одному (лічильник 1), колонка 2 — у дванадцяти (12), колонка 3 — у всіх (123).
 * Дані одноразові. ⛔ Без стенда файл ПАДАЄ (вхід/API), а не пропускається (honesty-guard).
 */
test.describe.configure({ timeout: 600_000 });

const Stamp = Date.now().toString(36).toUpperCase().slice(-6);
const TableCode = `TCH${Stamp}`;
const Rows = 123;
/** Колонка → скільки рядків у ній ПОРОЖНІ (= очікуваний лічильник у шапці). */
const Required = [
  { code: 'REQ1', header: 'Description of equipment', empty: 1 },
  { code: 'REQ2', header: 'Description of installed capacity and the operating mode of the unit', empty: 12 },
  { code: 'REQ3', header: 'Fuel type used for the start-up of the boiler house during a cold season', empty: 123 },
] as const;

async function ok<T>(response: APIResponse, what: string): Promise<T> {
  const body = await response.text();
  expect(response.status(), `${what}: ${String(response.status())} ${body.slice(0, 1500)}`).toBeLessThan(300);

  return (body.length > 0 ? JSON.parse(body) : {}) as T;
}

function column(ordinal: number, header: string, dataType: string, extra: Record<string, unknown> = {}): Record<string, unknown> {
  return {
    headerL10n: { en: header, ru: `${header} (ru)` },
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
    ...extra,
  };
}

interface Arranged {
  readonly documentId: number;
  readonly anchor: number;
}

async function arrange(request: APIRequestContext): Promise<Arranged> {
  const stamp = String(Date.now());
  const year = new Date().getUTCFullYear() - 1;
  const units = await ok<{ id: number; code: string }[]>(await request.get('/api/v1/units'), 'одиниці');
  const unitId = (units.find((unit) => unit.code === 't') ?? units[0])?.id ?? null;
  const template = await ok<{ templateId: number }>(
    await request.post('/api/v1/templates', { data: { code: `E2ETch${stamp}`, nameL10n: { en: `E2E col header badge ${stamp}` } } }),
    'шаблон',
  );
  const version = await ok<{ versionId: number }>(
    await request.post(`/api/v1/templates/${String(template.templateId)}/versions`, { data: { versionNumber: '1.0.0.0', cloneFromVersionId: null } }),
    'версія',
  );
  const base = `/api/v1/template-versions/${String(version.versionId)}`;
  await ok(await request.put(`${base}/layout`, { data: { layout: 'YearWithMonthColumns' } }), 'розкладка «рік»');
  await ok(
    await request.put(`${base}/sheets/S1`, { data: { nameL10n: { en: 'Equipment' }, ordinal: 1, isMandatory: true, isVisible: true, sheetGroup: null } }),
    'аркуш',
  );
  const table = await ok<{ id: number }>(
    await request.put(`${base}/sheets/S1/tables/${TableCode}`, {
      data: { nameL10n: { en: 'Equipment table' }, ordinal: 0, layoutKind: 'MonthsInColumns', rowMode: 'Dynamic', maxDynamicRows: 200 },
    }),
    'таблиця',
  );
  const columns: [string, Record<string, unknown>][] = [
    ...Required.map((r, i): [string, Record<string, unknown>] => [r.code, column(i, r.header, 'String', { isRequired: true, ...(i === 0 ? { unitId } : {}) })]),
    ['NAME', column(3, 'Name', 'String')],
    ...Array.from({ length: 12 }, (_, i): [string, Record<string, unknown>] => [
      `M${String(i + 1).padStart(2, '0')}`,
      column(i + 4, `Month ${String(i + 1).padStart(2, '0')}`, 'Decimal', { isMonthColumn: true, monthNumber: i + 1 }),
    ]),
  ];
  for (const [code, body] of columns) {
    await ok(await request.put(`${base}/tables/${String(table.id)}/columns/${code}`, { data: body }), `стовпець ${code}`);
  }
  // Обов'язкова колонка шаблону без правила не публікується (ECR-TMPL-4225): активне правило всієї таблиці накриває її.
  await ok(
    await request.put(`${base}/tables/${String(table.id)}/validation-rules/TCH_M01_NOT_NEGATIVE`, {
      data: { columnDefId: null, expression: '[M01] >= 0', isActive: true, messageL10n: { en: 'January must not be negative' }, scope: 1, severity: 'Warning' },
    }),
    'правило таблиці',
  );
  await ok(await request.post(`${base}/publish`, { data: { reason: 'e2e: column header badge' } }), 'публікація шаблону');
  const structure = await ok<{ sheets: { id: number }[] }>(await request.get(`${base}/structure`), 'структура');

  const policy = await ok<{ id: number }>(
    await request.post('/api/v1/projects/period-policies', {
      data: { code: `E2ETc${stamp}`, openOffsetDays: 0, graceOffsetDays: 3000, hardCloseOffsetDays: 3600, yearGraceOffsetDays: 3600 },
    }),
    'політика періодів',
  );
  const project = await ok<{ projectId: number }>(
    await request.post('/api/v1/projects', {
      data: {
        documentAccessMode: 'Legacy',
        code: `E2ETcPrj${stamp}`, nameL10n: { en: `E2E col header badge ${stamp}` }, periodKind: 'Monthly', timeZoneId: 'UTC',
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

  const document = await ok<{ documentId: number }>(
    await request.post('/api/v1/documents', {
      data: { projectId: project.projectId, sheetDefIds: structure.sheets.map((s) => s.id), templateVersionId: version.versionId },
    }),
    'документ',
  );
  const anchor = year * 100 + 1;
  for (let m = 1; m <= 12; m += 1) {
    await ok(await request.get(`/api/v1/documents/${String(document.documentId)}/tables?periodKey=${String(year * 100 + m)}`), `таблиці ${String(m)}`);
  }
  const tables = await ok<{ tableInstanceId: number; tableCode: string }[]>(
    await request.get(`/api/v1/documents/${String(document.documentId)}/tables?periodKey=${String(anchor)}`),
    'таблиці якоря',
  );
  const instance = tables.find((t) => t.tableCode === TableCode)?.tableInstanceId ?? 0;
  const rowKeys = Array.from({ length: Rows }, (_, i) => `R${String(i + 1).padStart(3, '0')}`);
  for (const rowKey of rowKeys) {
    await ok(await request.post(`/api/v1/documents/${String(document.documentId)}/rows`, { data: { tableInstanceId: instance, rowKey } }), `рядок ${rowKey}`);
  }
  const slice = await ok<{ periodKey: number; rows: { rowKey: string; rowVersion: number }[] }>(
    await request.get(`/api/v1/documents/${String(document.documentId)}/tables/${String(instance)}`),
    'зріз',
  );
  expect(slice.rows.length, 'рядків у зрізі').toBeGreaterThanOrEqual(Rows);
  // Рядок i має значення в NAME (тож «зі значенням»); обов'язкова колонка заповнена в усіх, крім останніх `empty` рядків.
  for (let from = 0; from < Rows; from += 30) {
    const chunk = slice.rows.filter((r) => rowKeys.includes(r.rowKey)).slice(from, from + 30);
    await ok(
      await request.patch(`/api/v1/documents/${String(document.documentId)}/cells`, {
        data: {
          tableInstanceId: instance,
          periodKey: slice.periodKey,
          origin: 'UserEdit',
          rows: chunk.map((row) => {
            const index = rowKeys.indexOf(row.rowKey);
            const filled = Required.filter((r) => index < Rows - r.empty).map((r) => ({ columnCode: r.code, value: 'x' }));

            return { rowKey: row.rowKey, baseVersion: row.rowVersion, cells: [{ columnCode: 'NAME', value: `Unit ${String(index + 1)}` }, ...filled] };
          }),
        },
      }),
      `значення ${String(from)}`,
    );
  }

  return { documentId: document.documentId, anchor };
}

async function preference(page: Page, key: 'theme' | 'language', value: string): Promise<void> {
  await ok(
    await page.request.put(`/api/v1/me/preferences/${key}`, { headers: { 'Content-Type': 'application/json' }, data: JSON.stringify(value) }),
    `налаштування ${key}`,
  );
}

async function shot(page: Page, name: string): Promise<void> {
  const body = await page.screenshot({ fullPage: false });
  await test.info().attach(name, { body, contentType: 'image/png' });
  const dir = process.env['ECR_E2E_SHOTS_DIR'] ?? '';
  if (dir !== '') {
    mkdirSync(dir, { recursive: true });
    await page.screenshot({ path: path.join(dir, `${name}.png`) });
  }
}

interface BadgeGeometry {
  readonly code: string;
  readonly text: string;
  readonly problems: string[];
}

/** Для КОЖНОГО лічильника в шапці: рамка всередині комірки й усіх обрізаючих предків, число не обрізане, назва не зрізана. */
async function measure(page: Page): Promise<BadgeGeometry[]> {
  return page.evaluate(() => {
    const eps = 0.75;
    const out: { code: string; text: string; problems: string[] }[] = [];
    for (const badge of Array.from(document.querySelectorAll<HTMLElement>('revo-grid revogr-header .ecr-header-required-count'))) {
      const problems: string[] = [];
      const code = badge.getAttribute('data-needs-input-column') ?? '';
      const text = (badge.textContent ?? '').trim();
      const box = badge.getBoundingClientRect();
      const cell = badge.closest<HTMLElement>('.rgHeaderCell');
      if (cell === null) {
        out.push({ code, text, problems: ['лічильник поза .rgHeaderCell'] });
        continue;
      }
      const cellBox = cell.getBoundingClientRect();
      if (box.width === 0 || box.height === 0) problems.push('лічильник без розміру');
      if (box.top < cellBox.top - eps || box.bottom > cellBox.bottom + eps) problems.push(`по вертикалі поза коміркою: ${box.top.toFixed(1)}–${box.bottom.toFixed(1)} проти ${cellBox.top.toFixed(1)}–${cellBox.bottom.toFixed(1)}`);
      if (box.left < cellBox.left - eps || box.right > cellBox.right + eps) problems.push(`по горизонталі поза коміркою: ${box.left.toFixed(1)}–${box.right.toFixed(1)} проти ${cellBox.left.toFixed(1)}–${cellBox.right.toFixed(1)}`);
      // Кожен предок, що обрізає (overflow ≠ visible), мусить повністю містити рамку лічильника.
      for (let node: HTMLElement | null = badge.parentElement; node !== null && node !== cell.parentElement; node = node.parentElement) {
        const style = getComputedStyle(node);
        if (style.overflowX === 'visible' && style.overflowY === 'visible') continue;
        const r = node.getBoundingClientRect();
        const label = `${node.tagName.toLowerCase()}.${node.className}`;
        if (style.overflowY !== 'visible' && (box.top < r.top - eps || box.bottom > r.bottom + eps)) problems.push(`обрізається по висоті предком ${label}: ${box.top.toFixed(1)}–${box.bottom.toFixed(1)} проти ${r.top.toFixed(1)}–${r.bottom.toFixed(1)}`);
        if (style.overflowX !== 'visible' && (box.left < r.left - eps || box.right > r.right + eps)) problems.push(`обрізається по ширині предком ${label}: ${box.left.toFixed(1)}–${box.right.toFixed(1)} проти ${r.left.toFixed(1)}–${r.right.toFixed(1)}`);
      }
      // J11: the ring is lower than 24 px, what answers to a click is not. The columns out of the window can't be asked.
      const middle = { x: (box.left + box.right) / 2, y: (box.top + box.bottom) / 2 };
      if (document.elementFromPoint(middle.x, middle.y) === badge) {
        const hits = (dx: number, dy: number): number => {
          let steps = 0;
          while (steps < 100 && document.elementFromPoint(middle.x + dx * steps * 0.5, middle.y + dy * steps * 0.5) === badge) steps += 1;

          return steps * 0.5;
        };
        const high = hits(0, -1) + hits(0, 1);
        const wide = hits(-1, 0) + hits(1, 0);
        if (high < 23.5 || wide < 23.5) problems.push(`target ${wide.toFixed(1)} x ${high.toFixed(1)} px, not 24`);
      }
      if (badge.scrollWidth > badge.clientWidth + 1) problems.push(`число обрізане: scrollWidth ${String(badge.scrollWidth)} > clientWidth ${String(badge.clientWidth)}`);
      // The number itself, not `scrollHeight`: that one counts the area of the click too, which is higher than the ring on purpose.
      const digits = document.createRange();
      digits.selectNodeContents(badge);
      const number = digits.getBoundingClientRect();
      if (number.top < box.top - eps || number.bottom > box.bottom + eps) problems.push(`число обрізане по висоті: ${number.top.toFixed(1)}–${number.bottom.toFixed(1)} проти ${box.top.toFixed(1)}–${box.bottom.toFixed(1)}`);
      // Зірочка поруч — теж видима.
      const star = badge.parentElement?.querySelector<HTMLElement>('.ecr-header-required') ?? null;
      if (star !== null) {
        const s = star.getBoundingClientRect();
        if (s.bottom > cellBox.bottom + eps || s.top < cellBox.top - eps || s.right > cellBox.right + eps) problems.push('зірочка поза коміркою');
      }
      // Назва: або повністю в межах свого блоку, або з трикрапкою — але ЖОДНОГО рядка, зрізаного навпіл по висоті.
      const name = badge.closest<HTMLElement>('.ecr-header-name');
      if (name !== null) {
        const nameBox = name.getBoundingClientRect();
        if (nameBox.bottom > cellBox.bottom + eps || nameBox.top < cellBox.top - eps) problems.push('блок назви вилізає за комірку');
        const lineHeight = parseFloat(getComputedStyle(name).lineHeight);
        // The lines of the text only: the box of the name reaches above its first line on purpose (F220, room for the marks over the capitals).
        const lines: DOMRect[] = [];
        const texts = document.createTreeWalker(name, NodeFilter.SHOW_TEXT);
        while (texts.nextNode() !== null) {
          const range = document.createRange();
          range.selectNodeContents(texts.currentNode);
          lines.push(...Array.from(range.getClientRects()));
        }
        for (const rect of lines) {
          if (rect.height === 0 || rect.width === 0) continue;
          const hiddenTop = nameBox.top - rect.top;
          const hiddenBottom = rect.bottom - nameBox.bottom;
          // Рядок (не лічильник — той перевірений вище), чия частина лежить за межею блоку, — зрізаний рядок. Поле 1-2 px - це вільний вихід гліфа за межу рядка (line-height 1.1), не обрізка.
          const visible = rect.height - Math.max(0, hiddenTop) - Math.max(0, hiddenBottom);
          if (rect.height >= (Number.isFinite(lineHeight) ? lineHeight * 0.5 : 6) && visible > 1 && visible < rect.height - 2.5) {
            problems.push(`рядок назви зрізаний: видно ${visible.toFixed(1)} з ${rect.height.toFixed(1)} px`);
            break;
          }
        }
      }
      out.push({ code, text, problems });
    }

    return out;
  });
}

/**
 * Усі комірки шапки (групові, назви колонок, одиниці, закріплені): жоден підпис не виходить за свою комірку по вертикалі
 * і не обрізаний по висоті власним `overflow` (горизонтальна трикрапка — штатна, тут її не рахуємо).
 */
async function measureAllHeaders(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const eps = 0.75;
    const problems: string[] = [];
    for (const cell of Array.from(document.querySelectorAll<HTMLElement>('revo-grid revogr-header .rgHeaderCell'))) {
      const cellBox = cell.getBoundingClientRect();
      if (cellBox.width === 0 || cellBox.height === 0) continue;
      const who = (cell.textContent ?? '').replace(/\s+/g, ' ').trim().slice(0, 40);
      for (const part of Array.from(cell.querySelectorAll<HTMLElement>('.ecr-header-name, .ecr-header-unit, .ecr-hg-label, .ecr-header-required, .ecr-header-month-status'))) {
        const r = part.getBoundingClientRect();
        if (r.width === 0 || r.height === 0) continue;
        // F220: рамка назви сягає вище за перший рядок (місце для Й і Ё); рядок починається під її внутрішнім відступом.
        const top = r.top + parseFloat(getComputedStyle(part).paddingTop);
        if (top < cellBox.top - eps || r.bottom > cellBox.bottom + eps) {
          problems.push(`«${who}» ${part.className}: поза коміркою по вертикалі ${top.toFixed(1)}–${r.bottom.toFixed(1)} проти ${cellBox.top.toFixed(1)}–${cellBox.bottom.toFixed(1)}`);
        }
        if (part.matches('.ecr-header-unit, .ecr-hg-label') && part.scrollHeight > part.clientHeight + 1) {
          problems.push(`«${who}» ${part.className}: текст обрізаний по висоті ${String(part.scrollHeight)} > ${String(part.clientHeight)}`);
        }
      }
    }

    return problems;
  });
}

async function openAndMeasure(page: Page, width: number, theme: 'light' | 'dark', language: string, documentId: number, anchor: number): Promise<void> {
  await page.setViewportSize({ width, height: 900 });
  await preference(page, 'language', language);
  await preference(page, 'theme', theme);
  await page.goto(`/documents/${String(documentId)}?periodKey=${String(anchor)}`);
  await expect(page.locator('revo-grid').first()).toBeVisible({ timeout: 60_000 });
  const badges = page.locator('revo-grid revogr-header .ecr-header-required-count');
  // Лічильники приходять із зрізу після першого кадру: чекаємо всі три з очікуваними числами.
  await expect
    .poll(async () => (await badges.allTextContents()).map((t) => t.trim()).sort(), { timeout: 60_000, message: 'лічильники в шапці' })
    .toEqual(Required.map((r) => String(r.empty)).sort());
  await page.waitForTimeout(500);
  const header = page.locator('revo-grid revogr-header').first();
  await header.scrollIntoViewIfNeeded();
  const geometry = await measure(page);
  await shot(page, `col-header-badge-${String(width)}-${theme}-${language}`);
  const everything = await measureAllHeaders(page);
  expect(everything, `підписи шапки обрізані @${String(width)} ${theme} ${language}:\n${everything.join('\n')}`).toEqual([]);
  const bad = geometry.filter((g) => g.problems.length > 0).map((g) => `«${g.text}» (${g.code}) @${String(width)} ${theme} ${language}: ${g.problems.join('; ')}`);
  expect(bad, `лічильник у шапці обрізаний:\n${bad.join('\n')}`).toEqual([]);
  // Висота шапки не росте від довгої назви з лічильником: усі комірки шапки однієї висоти.
  const heights = await page.locator('revo-grid revogr-header .rgHeaderCell').evaluateAll((cells) =>
    cells.map((cell) => Math.round(cell.getBoundingClientRect().height)),
  );
  expect(new Set(heights).size, `висота комірок шапки різна: ${heights.join(',')}`).toBeLessThanOrEqual(1);
}

test('column header badge (any width, theme, 1–3 digits) is fully visible and not clipped', async ({ page }) => {
  await signIn(page);
  const arranged = await arrange(page.request);
  try {
    for (const width of [1366, 1600]) {
      for (const theme of ['light', 'dark'] as const) {
        for (const language of ['ru', 'kz', 'en']) await openAndMeasure(page, width, theme, language, arranged.documentId, arranged.anchor);
      }
    }
    // Закріплені колонки (меню «View»): та сама перевірка на останньому стані сторінки (1600, dark) і на 1366.
    for (const width of [1366, 1600]) {
      await page.setViewportSize({ width, height: 900 });
      const select = page.locator('[data-frozen-columns] select');
      if (!(await select.isVisible())) await page.locator('[data-grid-view-menu]').first().click();
      await expect(select).toBeVisible({ timeout: 10_000 });
      const options = await select.locator('option').evaluateAll((nodes) => nodes.map((n) => (n as HTMLOptionElement).value));
      const pinned = options.find((value) => value !== 'default' && value !== 'none' && value !== '0') ?? options[options.length - 1] ?? '';
      await select.selectOption(pinned);
      // Escape closes the menu only while the focus is in it; left open, it lies over the headings that are measured.
      await page.locator('[data-grid-view-menu]').first().click();
      await expect(select).toBeHidden({ timeout: 10_000 });
      await page.waitForTimeout(800);
      const frozen = [...(await measureAllHeaders(page)), ...(await measure(page)).flatMap((g) => g.problems.map((p) => `«${g.text}» ${p}`))];
      await shot(page, `col-header-badge-frozen-${String(width)}`);
      expect(frozen, `закріплені колонки @${String(width)}:\n${frozen.join('\n')}`).toEqual([]);
    }
  } finally {
    await preference(page, 'theme', 'light');
    await preference(page, 'language', 'en');
  }
});

/** The style of the grid on a page of its own (as in `headerHiddenLine.spec.ts`): the cases need no document, only the width of a column. */
const HeaderStyle = ['src/shared/theme/cell-states.css', 'src/features/grid/cellEditors.css'].map((file) => readFileSync(path.resolve(file), 'utf8')).join('\n');
const HeaderFrame = `
  * { box-sizing: border-box; }
  :root { --ecr-sunken: #fff; --ecr-text: #000; --ecr-border-strong: #ccc; --ecr-muted: #555; --mantine-font-family-monospace: monospace; }
  :root[data-mantine-color-scheme='dark'] { --ecr-sunken: #222; --ecr-text: #eee; color-scheme: dark; }
  body { margin: 0; font-family: Arial, sans-serif; font-size: 12px; }
  button { font: inherit; }
  revo-grid, revogr-header { display: block; }
  .rgHeaderCell { position: relative; float: left; display: flex; height: 45px; padding: 0 10px; overflow: hidden; line-height: 45px; }
  .header-content { flex: 0 1 auto; overflow: hidden; white-space: nowrap; }`;
const HeaderWords = [
  { language: 'en', names: ['Fuel', 'Running hours of the main pump'], state: 'Submitted', unit: 'MJ/st. m3', late: 'Added after the approval' },
  { language: 'ru', names: ['Йод', 'Часы работы главного насоса'], state: 'Утверждён', unit: 'ст. м3/сут', late: 'Добавлена после утверждения' },
  { language: 'kz', names: ['Су', 'Негізгі сорғының жұмыс сағаттары'], state: 'Тапсырылған', unit: 'ст. м3/тәул', late: 'Бекітілгеннен кейін қосылған' },
];

for (const width of [1366, 1600]) {
  for (const theme of ['light', 'dark'] as const) {
    test(`J11: the state of a month stands under the name, answers to 24 px, and the unit is whole (${String(width)}, ${theme})`, async ({ page }) => {
      const cells = HeaderWords.flatMap((word) =>
        word.names.flatMap((name) =>
          ['text', 'button'].flatMap((state) =>
            ['', 'unit', 'late', 'unit late'].flatMap((lines) =>
              ['', 'count'].flatMap((count) =>
                [false, true].map((numeric) => {
                  const tag = state === 'button' ? 'button' : 'span';
                  const number = count === '' ? '' : '<span class="ecr-header-required"> *</span><button type="button" class="ecr-header-required-count">7</button>';

                  // 140 px is the width of a column nobody has changed (`DefaultColumnWidth`).
                  return (
                    `<div class="rgHeaderCell${numeric ? ' ecr-header-numeric' : ''}" data-who="${word.language} ${name.slice(0, 7)}, ${state}, ${lines}, ${count}, ${numeric ? 'number' : 'text'}" style="width:140px">` +
                    `<div class="header-content"><span class="ecr-header-two-line"><span class="ecr-header-name"><span><span>${name}</span>${number}</span><span class="ecr-header-sr">, </span>` +
                    `<${tag} class="ecr-header-month-status${state === 'button' ? ' ecr-header-month-status--action' : ''}">${word.state}</${tag}></span>` +
                    (lines.includes('unit') ? `<span class="ecr-header-unit">${word.unit}</span>` : '') +
                    (lines.includes('late') ? `<span class="ecr-header-late">${word.late}</span>` : '') +
                    '</span></div></div>'
                  );
                }),
              ),
            ),
          ),
        ),
      );
      await page.setViewportSize({ width, height: 1600 });
      await page.setContent(
        `<style>${HeaderFrame}</style><style>${HeaderStyle}</style><revo-grid theme="compact"><revogr-header>${cells.join('')}</revogr-header></revo-grid>`,
      );
      await page.evaluate((scheme) => document.documentElement.setAttribute('data-mantine-color-scheme', scheme), theme);
      const result = await page.evaluate(() => {
        const problems: string[] = [];
        let asked = 0;
        const textOf = (element: Element): DOMRect => {
          const range = document.createRange();
          range.selectNodeContents(element);

          return range.getClientRects()[0] ?? element.getBoundingClientRect();
        };
        /** The lines of the name that are seen (a longer name has a hidden one below its box). */
        const nameLines = (header: Element): DOMRect[] => {
          const text = header.querySelector('.ecr-header-name > span > span') as Element;
          const box = text.getBoundingClientRect();
          const range = document.createRange();
          range.selectNodeContents(text);

          return Array.from(range.getClientRects()).filter((line) => (line.top + line.bottom) / 2 < box.bottom);
        };
        /** How many px of the vertical line through `x` answer for the element. */
        const height = (element: Element, x: number, y: number): number => {
          let px = 0;
          for (const step of [-0.5, 0.5]) for (let at = y; document.elementFromPoint(x, at) === element; at += step) px += 0.5;

          return px;
        };
        for (const header of Array.from(document.querySelectorAll<HTMLElement>('.rgHeaderCell'))) {
          const who = header.dataset['who'] ?? '';
          const numeric = header.classList.contains('ecr-header-numeric');
          const name = textOf(header.querySelector('.ecr-header-name > span > span') as Element);
          const count = header.querySelector('.ecr-header-required-count');
          const status = header.querySelector('.ecr-header-month-status') as Element;
          const state = textOf(status);
          // In a column of numbers the lines end at one edge; with an asterisk or a counter the name is not the last on its line.
          const apart = numeric ? state.right - name.right : state.left - name.left;
          if ((!numeric || count === null) && Math.abs(apart) > 1) problems.push(`${who}: the state stands ${apart.toFixed(1)} px from the name`);
          const unit = header.querySelector('.ecr-header-unit');
          const middle = (state.top + state.bottom) / 2;
          if (status.tagName === 'BUTTON') {
            asked += 1;
            for (const x of [state.left + 3, state.right - 3]) {
              if (document.elementFromPoint(x, middle) !== status) problems.push(`${who}: a click on the text of the state does not reach it`);
            }
            // The texts of the name and of the unit belong to the header, so 24 px are asked for where neither stands: beside them, or without them.
            // Under a name of two lines there is no such place: the equal choice in the strip of months has the 24 px (the last test of this file).
            const free = Array.from({ length: 60 }, (_, step) => header.getBoundingClientRect().left + 2 + step * 2);
            const high = Math.max(...free.map((x) => height(status, x, middle + 1)));
            const lines = nameLines(header);
            if (high < 23.5 && lines.length < 2) problems.push(`${who}: the state answers to ${high.toFixed(1)} px`);
            for (const text of [...lines, ...(unit === null ? [] : [textOf(unit)])]) {
              const at = document.elementFromPoint(text.left + Math.min(text.width, 40) / 2, (text.top + text.bottom) / 2);
              if (at === null || at === status || !header.contains(at)) problems.push(`${who}: a click on the name or the unit goes to the state`);
            }
          }
          if (status.scrollWidth > status.clientWidth + 1) problems.push(`${who}: the state is cut, ${String(status.clientWidth)} of ${String(status.scrollWidth)} px`);
          if (count !== null) {
            asked += 1;
            const ring = count.getBoundingClientRect();
            const high = height(count, (ring.left + ring.right) / 2, (ring.top + ring.bottom) / 2);
            // Under the middle of the counter: its click must not take the line of the state.
            const under = (ring.left + ring.right) / 2;
            if (status.tagName === 'BUTTON' && under > state.left && under < state.right && document.elementFromPoint(under, state.top + 2) === count) {
              problems.push(`${who}: the counter takes the clicks of the state below it`);
            }
            if (high < 23.5 || ring.width < 23.5) problems.push(`${who}: the counter answers to ${ring.width.toFixed(1)} x ${high.toFixed(1)} px`);
          }
          if (unit !== null && unit.scrollWidth > unit.clientWidth) problems.push(`${who}: the unit is cut, ${String(unit.clientWidth)} of ${String(unit.scrollWidth)} px`);
        }

        return { asked, problems };
      });

      await shot(page, `month-header-lines-${String(width)}-${theme}`);
      expect(result.asked).toBeGreaterThan(100);
      expect(result.problems, result.problems.join('\n')).toEqual([]);
    });
  }
}

/** Where a name of two lines leaves the state less than 24 px, the button of the same month in the strip is the equal way (WCAG 2.5.8, "Equivalent"). */
test('J11: every month of the strip answers to 24 x 24 px, in one row and in two', async ({ page }) => {
  const style = readFileSync(path.resolve('src/features/documents/header/docHead.css'), 'utf8');
  for (const width of [620, 320]) {
    await page.setContent(`<!doctype html><style>* { box-sizing: border-box; } button { margin: 0; padding: 0; } ${style}</style>
      <div style="padding:20px"><div class="ecr-month-strip" style="width:${String(width)}px">${Array.from({ length: 12 }, (_, month) =>
        `<button class="ecr-month-strip-btn" data-strip-cell="submitted" data-month="${String(month + 1)}"><span class="ecr-month-strip-name">Mon</span></button>`).join('')}</div></div>`);
    const small = await page.evaluate(() => {
      const reach = (element: Element, stepX: number, stepY: number): number => {
        const box = element.getBoundingClientRect();
        let steps = 0;
        const from = { x: (box.left + box.right) / 2, y: (box.top + box.bottom) / 2 };
        for (const way of [-0.25, 0.25]) for (let at = 1; document.elementFromPoint(from.x + stepX * way * at, from.y + stepY * way * at)?.closest('button') === element; at += 1) steps += 1;

        return steps / 4;
      };

      return Array.from(document.querySelectorAll<HTMLElement>('.ecr-month-strip-btn'))
        .map((button) => ({ month: button.dataset['month'], wide: reach(button, 1, 0), high: reach(button, 0, 1) }))
        .filter((button) => button.wide < 23.5 || button.high < 23.5);
    });
    expect(small, `strip of ${String(width)} px`).toEqual([]);
  }
});

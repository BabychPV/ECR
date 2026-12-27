import { expect, test, type Page } from '@playwright/test';
import { axeViolations } from './axeRule';

/**
 * Закріплені ключові колонки сітки документа у СПРАВЖНЬОМУ `DocumentGrid` і справжньому RevoGrid:
 * типове закріплення видно після горизонтальної прокрутки; вибір користувача переживає перезавантаження;
 * стрілки через межу закріплення; копія з закріпленої колонки -> вставка в прокручувану ляже в ту колонку;
 * «None»/«Default»; межа читається в обох темах.
 *
 * ⚠ Стенд БД не потрібен (як `cellColor.spec.ts`): сторінка `/_key-commit-gate/document` (DEV-маршрут) показує
 * справжній `DocumentGrid`. Її власний «сервер» (2 колонки) тут замінено широким зрізом: `addInitScript` ставить
 * прапорець `__standFetchInstalled` ДО скриптів застосунку, і сторінка свій `fetch` не підміняє. Налаштування
 * користувача (`/me/preferences`) тримаються в `sessionStorage` — вони переживають `page.reload()`, як на сервері.
 * Запуск без стенда: `ECR_E2E_OPTIONAL=1 npx playwright test e2e/gridFrozenColumns.spec.ts`.
 *
 * ⚠ Фікстура: підпис рядка + CODE, NAME (рядкові, вузькі) + M1..M10 (десяткові) = 12 колонок даних, тобто таблиця ШИРОКА
 * (`MinDataColumnsForDefaultFreeze`). Типово закріплюються підпис, CODE,
 * NAME (3 колонки); M1 - перша прокручувана. Вузька таблиця (менше 12 колонок даних) типово НЕ закріплює нічого. Ширина підпису стиснута налаштуванням користувача (90 px), щоб у стенді
 * шириною 480 px лишалася прокручувана частина.
 */
const DocStand = '/_key-commit-gate/document';
const TableDefId = 9_001;
/** Три закріплені колонки по 90 px = 270 px; з запасом на межу й рамки. */
const PinnedWidthCeiling = 300;
const Rows = 6;

interface StandProbe {
  __patches: { rowKey: string; cells: { columnCode: string; value: unknown }[] }[];
  __prefWrites: { method: string; key: string; value: unknown }[];
}

/** Виконується У БРАУЗЕРІ до скриптів застосунку: широкий зріз, PATCH, довідники, налаштування користувача. */
function installWideStand(config: { documentId: number; tableInstanceId: number; tableDefId: number; rows: number; numeric: number }): void {
  const w = window as unknown as StandProbe & { __standFetchInstalled?: boolean };
  w.__standFetchInstalled = true;
  w.__patches = [];
  w.__prefWrites = [];

  const prefsKey = 'e2e.frozen.prefs';
  const readPrefs = (): { key: string; value: unknown; updatedAt: string }[] => {
    const raw = sessionStorage.getItem(prefsKey);
    if (raw !== null) return JSON.parse(raw) as { key: string; value: unknown; updatedAt: string }[];

    // Підпис рядка стиснуто до 90 px (налаштування користувача).
    return [{ key: `grid.columnWidths.${String(config.tableDefId)}`, value: { __rowLabel: 90 }, updatedAt: '2026-11-05T00:00:00Z' }];
  };
  const writePrefs = (items: unknown[]): void => sessionStorage.setItem(prefsKey, JSON.stringify(items));

  const column = (code: string, ordinal: number, dataType: string, widthPx: number | null) => ({
    code,
    dataType,
    defaultValue: null,
    displayFormat: null,
    header: code,
    id: ordinal + 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    lookupRegistryDefId: null,
    ordinal,
    unitId: null,
    unitSymbol: null,
    widthPx,
  });

  const columns = [
    column('CODE', 0, 'String', 90),
    column('NAME', 1, 'String', 90),
    ...Array.from({ length: config.numeric }, (_, i) => column(`M${String(i + 1)}`, i + 2, 'Decimal', null)),
  ];
  const stored = new Map<string, Record<string, unknown>>();

  const slice = () => ({
    cellConfirmations: {},
    cellPermissions: {},
    cellStyles: {},
    periodKey: 202_609,
    tableInstanceId: config.tableInstanceId,
    columns,
    rows: Array.from({ length: config.rows }, (_, index) => {
      const rowKey = `R${String(index + 1)}`;
      const cells: Record<string, unknown> = { CODE: `C${String(index + 1)}`, NAME: String(101 + index) };
      for (let m = 1; m <= config.numeric; m += 1) cells[`M${String(m)}`] = String(m);

      return {
        cells: { ...cells, ...stored.get(rowKey) },
        isOrphaned: false,
        label: `Row ${String(index + 1)}`,
        ordinal: index,
        rowKey,
        rowVersion: `v${String(index)}`,
        rowKind: 'Item',
      };
    }),
  });

  const json = (body: unknown, status = 200): Response =>
    new Response(status === 204 ? null : JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

  const original = window.fetch.bind(window);
  window.fetch = async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url;
    const path = new URL(url, window.location.origin).pathname;
    const method = init?.method ?? 'GET';

    if (new RegExp(`/documents/${String(config.documentId)}/cells$`).test(path) && method === 'PATCH') {
      const rows = (JSON.parse(String(init?.body)) as { rows: StandProbe['__patches'] }).rows;
      w.__patches.push(...rows);
      for (const row of rows) {
        const cells = { ...stored.get(row.rowKey) };
        for (const cell of row.cells) cells[cell.columnCode] = cell.value;
        stored.set(row.rowKey, cells);
      }

      return json({ appliedCells: rows.length, rowVersions: {}, validation: [] });
    }
    // ✎ perf-doc93: сітка читає зріз через `…/compact` (клієнт приймає й повну форму).
    if (new RegExp(`/documents/${String(config.documentId)}/tables/${String(config.tableInstanceId)}(/compact)?$`).test(path)) {
      return json(slice());
    }
    if (/\/(registries|units)$/.test(path)) return json([]);
    // `DocumentGrid` читає профіль (цілі Lookup за правом `Registry.View`); без цього стенд мав би 401 → редірект на /login.
    if (/\/api\/v1\/me$/.test(path)) {
      return json({
        userId: 9_001,
        userName: 'stand',
        language: 'en',
        permissions: ['Registry.View'],
        denies: [],
        grants: {},
        mustChangePassword: false,
        isSimulation: false,
        simulatedForUserId: null,
      });
    }
    if (/\/me\/preferences$/.test(path)) return json(readPrefs());

    const single = /\/me\/preferences\/([^/]+)$/.exec(path);
    if (single !== null) {
      const key = decodeURIComponent(single[1] ?? '');
      const rest = readPrefs().filter((item) => item.key !== key);
      if (method === 'PUT') {
        const value = JSON.parse(String(init?.body)) as unknown;
        w.__prefWrites.push({ method, key, value });
        writePrefs([...rest, { key, value, updatedAt: new Date().toISOString() }]);

        return json({ key, value, updatedAt: new Date().toISOString() });
      }
      if (method === 'DELETE') {
        w.__prefWrites.push({ method, key, value: null });
        writePrefs(rest);

        return json(null, 204);
      }
    }

    return original(input, init);
  };
}

/** `numeric` - скільки десяткових колонок після CODE і NAME: 10 -> 12 колонок даних (широка), 3 -> 5 (вузька). */
async function open(page: Page, scheme: 'light' | 'dark' = 'light', numeric = 10, rows = Rows): Promise<void> {
  await page.emulateMedia({ colorScheme: scheme });
  await page.addInitScript(installWideStand, {
    documentId: 9_001,
    tableInstanceId: 9_001,
    tableDefId: TableDefId,
    rows,
    numeric,
  });
  await page.goto(DocStand);
  await expect(scrolledCell(page, 0, 0)).toBeVisible({ timeout: 30_000 });
  if (numeric >= 10) await expect(pinnedCell(page, 0, 2)).toBeVisible({ timeout: 30_000 });
}

/**
 * Закріплений в'юпорт: `col` - 0 підпис, 1 CODE, 2 NAME.
 * ⚠ Рядок підсумків (`pinnedBottomSource`) має ті самі `data-rgrow`/`data-rgcol`, а його комірка підпису - без
 * `data-grid-totals`. Тому рядок даних вибирається за `aria-rowindex` (заголовок - 1, рядок даних `row` - `row + 2`;
 * груп шапки у приладі немає).
 */
const dataRow = (row: number) => `[aria-rowindex="${String(row + 2)}"]`;

const pinnedCell = (page: Page, row: number, col: number) =>
  page.locator(`revo-grid revogr-viewport-scroll.colPinStart .rgCell${dataRow(row)}[data-rgcol="${String(col)}"]`);

/** Прокручуваний в'юпорт: `col` - 0 M1, 1 M2, ... (без рядка підсумків). */
const scrolledCell = (page: Page, row: number, col: number) =>
  page.locator(`revo-grid revogr-viewport-scroll.rgCol .rgCell${dataRow(row)}[data-rgcol="${String(col)}"]`);

const header = (page: Page, name: string) =>
  page.locator('revo-grid revogr-header .rgHeaderCell').filter({ hasText: new RegExp(`^${name}$`) });

const freezeSelect = (page: Page) => page.locator('[data-frozen-columns] select');

/** ✎ AC-5 п.3: закріплення колонок — у меню «View ▾» панелі таблиці; відкрити, якщо ще закрите. */
async function freeze(page: Page): Promise<ReturnType<typeof freezeSelect>> {
  if (!(await freezeSelect(page).isVisible())) await page.locator('[data-grid-view-menu]').first().click();
  await expect(freezeSelect(page)).toBeVisible({ timeout: 10_000 });
  return freezeSelect(page);
}

const formulaBar = (page: Page) => page.locator('[data-formula-bar]');

const patches = (page: Page) => page.evaluate(() => (window as unknown as StandProbe).__patches);

const prefWrites = (page: Page) => page.evaluate(() => (window as unknown as StandProbe).__prefWrites);

test('типове закріплення: підпис, CODE і NAME лишаються на місці після горизонтальної прокрутки', async ({ page }) => {
  await open(page);

  const grid = page.locator('revo-grid');
  const before = await grid.boundingBox();
  expect(before).not.toBeNull();

  await expect(pinnedCell(page, 0, 0)).toHaveText('Row 1');
  await expect(await freeze(page)).toHaveValue('default');

  // Прокручуємо до кінця прокручуваної частини: M1 виходить, M8 з'являється.
  await grid.evaluate(async (element) => {
    await (element as unknown as { scrollToColumnIndex: (index: number) => Promise<void> }).scrollToColumnIndex(7);
  });
  await expect(header(page, 'M8')).toBeVisible();

  const left = before?.x ?? 0;
  const right = left + (before?.width ?? 0);

  // Закріплені заголовки лишилися в межах сітки зліва (не поїхали разом з прокруткою), а M8 - в межах справа.
  for (const name of ['CODE', 'NAME']) {
    await expect(header(page, name)).toBeVisible();
    const box = await header(page, name).boundingBox();
    expect(box?.x ?? -1).toBeGreaterThanOrEqual(left - 1);
    expect((box?.x ?? 0) + (box?.width ?? 0)).toBeLessThanOrEqual(left + PinnedWidthCeiling);
  }
  const last = await header(page, 'M8').boundingBox();
  expect((last?.x ?? 0) + (last?.width ?? 0)).toBeLessThanOrEqual(right + 1);
  await expect(pinnedCell(page, 0, 2)).toHaveText('101');
});

test('вибір «None» переживає перезавантаження, «Default» його скидає', async ({ page }) => {
  await open(page);

  await (await freeze(page)).selectOption('0');
  await expect(page.locator('revo-grid revogr-viewport-scroll.colPinStart .rgCell')).toHaveCount(0);
  await expect.poll(async () => (await prefWrites(page)).map((w) => `${w.method}:${w.key}:${JSON.stringify(w.value)}`)).toEqual([
    `PUT:grid.frozenColumns.${String(TableDefId)}:0`,
  ]);

  await page.reload();
  await expect(scrolledCell(page, 0, 0)).toBeVisible({ timeout: 30_000 });
  await expect(await freeze(page)).toHaveValue('0');
  await expect(page.locator('revo-grid revogr-viewport-scroll.colPinStart .rgCell')).toHaveCount(0);

  await (await freeze(page)).selectOption('default');
  await expect(pinnedCell(page, 0, 2)).toBeVisible();
  await expect.poll(async () => (await prefWrites(page)).map((w) => w.method)).toEqual(['DELETE']);

  await page.reload();
  await expect(pinnedCell(page, 0, 2)).toBeVisible({ timeout: 30_000 });
  await expect(await freeze(page)).toHaveValue('default');
});

test('вибір «до колонки NAME» закріплює рівно підпис, CODE і NAME і переживає перезавантаження', async ({ page }) => {
  await open(page);

  // Значення = кількість закріплених колонок з підписом: 1 підпис, 2 CODE, 3 NAME, 4 M1.
  await (await freeze(page)).selectOption('4');
  await expect(pinnedCell(page, 0, 3)).toHaveText('1');

  await page.reload();
  await expect(pinnedCell(page, 0, 3)).toBeVisible({ timeout: 30_000 });
  await expect(await freeze(page)).toHaveValue('4');
});

test('стрілки через межу закріплення: фокус іде в сусідню колонку, а не в «ту саму» за x', async ({ page }) => {
  await open(page);

  await scrolledCell(page, 0, 0).click();
  await expect(formulaBar(page)).toContainText('M1');

  await page.keyboard.press('ArrowLeft');
  await expect(formulaBar(page)).toContainText('NAME');

  await page.keyboard.press('ArrowLeft');
  await expect(formulaBar(page)).toContainText('CODE');

  await page.keyboard.press('ArrowRight');
  await page.keyboard.press('ArrowRight');
  await expect(formulaBar(page)).toContainText('M1');

  await page.keyboard.press('ArrowRight');
  await expect(formulaBar(page)).toContainText('M2');
});

test('копія з закріпленої колонки, вставка в прокручувану: значення лягає в обрану колонку', async ({ page }) => {
  await open(page);

  // NAME рядка Row 2 = «102». Копіюємо з закріпленого в'юпорту...
  await pinnedCell(page, 1, 2).click();
  await expect(formulaBar(page)).toContainText('NAME');
  await page.keyboard.press('Control+c');

  // ...вставляємо в M3 того самого рядка (прокручуваний в'юпорт, x=2 -> глобальна колонка 5).
  await scrolledCell(page, 1, 2).click();
  await expect(formulaBar(page)).toContainText('M3');
  await page.keyboard.press('Control+v');

  await expect
    .poll(async () => (await patches(page)).flatMap((row) => row.cells.map((cell) => `${row.rowKey}:${cell.columnCode}:${String(cell.value)}`)))
    .toEqual(['R2:M3:102']);
  await expect(scrolledCell(page, 1, 2)).toContainText('102');
});

test('вставка з початку закріпленої колонки розкладається через межу: NAME -> M1', async ({ page }) => {
  await open(page);

  await pinnedCell(page, 0, 2).click();
  await expect(formulaBar(page)).toContainText('NAME');
  await page.evaluate(() => navigator.clipboard.writeText('555\t777'));
  await page.keyboard.press('Control+v');

  await expect
    .poll(async () =>
      (await patches(page))
        .flatMap((row) => row.cells.map((cell) => `${row.rowKey}:${cell.columnCode}:${String(cell.value)}`))
        .sort(),
    )
    .toEqual(['R1:M1:777', 'R1:NAME:555']);
});

for (const scheme of ['light', 'dark'] as const) {
  test(`межа закріплених колонок видна в темі ${scheme}`, async ({ page }) => {
    await open(page, scheme);

    const edge = await page.locator('revo-grid revogr-viewport-scroll.colPinStart').evaluate((node) => {
      const style = getComputedStyle(node, '::after');

      return { width: style.width, background: style.backgroundColor, content: style.content };
    });

    expect(edge.width).toBe('1px');
    expect(edge.content).not.toBe('none');
    // Колір береться зі змінної теми, а не літерал: він не прозорий.
    expect(edge.background).not.toBe('rgba(0, 0, 0, 0)');
  });
}

test('межа має різний колір у світлій і темній темі (змінна теми, а не літерал)', async ({ page }) => {
  const edgeColor = () =>
    page.locator('revo-grid revogr-viewport-scroll.colPinStart').evaluate((node) => getComputedStyle(node, '::after').backgroundColor);

  await open(page, 'light');
  const light = await edgeColor();

  await page.emulateMedia({ colorScheme: 'dark' });
  await page.reload();
  await expect(pinnedCell(page, 0, 2)).toBeVisible({ timeout: 30_000 });
  const dark = await edgeColor();

  expect(dark).not.toBe(light);
});

test('вузька таблиця (менше 12 колонок даних): типово нічого не закріплено, явний вибір закріплює', async ({ page }) => {
  await open(page, 'light', 3);

  await expect(page.locator('revo-grid revogr-viewport-scroll.colPinStart .rgCell')).toHaveCount(0);
  await expect(await freeze(page)).toHaveValue('default');

  // 1 підпис, 2 CODE, 3 NAME.
  await (await freeze(page)).selectOption('3');
  await expect(pinnedCell(page, 0, 2)).toHaveText('101');
  await expect(await freeze(page)).toHaveValue('3');
});

/**
 * AU-13 N2: при багатьох рядках прокручуються `.vertical-inner` і закріпленого (`colPinStart`), і основного (`rgCol`)
 * в'юпорта — axe `scrollable-region-focusable`. Обидві області в порядку Tab, з роллю `rowgroup`, і стрілка вниз на
 * сфокусованій закріпленій області гортає рядки (основна прокручується синхронно).
 */
test.describe('Grid scrollable rows are keyboard reachable', () => {
  test('pinned and scrolled rows regions pass axe scrollable region focusable', async ({ page }) => {
    await open(page, 'light', 10, 80);
    const inner = (cls: string) => page.locator(`revo-grid revogr-viewport-scroll.${cls} .vertical-inner`);

    for (const cls of ['colPinStart', 'rgCol']) {
      expect(await inner(cls).evaluate((el) => el.scrollHeight > el.clientHeight), `${cls}: рядків досить для прокрутки`).toBe(true);
      await expect(inner(cls)).toHaveAttribute('tabindex', '0');
      await expect(inner(cls)).toHaveAttribute('role', 'rowgroup');
    }
    expect(await axeViolations(page, 'scrollable-region-focusable', 'revo-grid')).toEqual([]);
    expect(await axeViolations(page, 'aria-required-children', 'revo-grid')).toEqual([]);

    await inner('colPinStart').focus();
    await page.keyboard.press('PageDown');
    await expect.poll(() => inner('rgCol').evaluate((el) => el.scrollTop)).toBeGreaterThan(0);
  });
});

/** «View», the choice of frozen columns, the menu closed by the same button - the focus stays on it, outside the table. */
async function freezeAndCloseView(page: Page, choice: string): Promise<void> {
  await (await freeze(page)).selectOption(choice);
  await closeView(page);
}

async function closeView(page: Page): Promise<void> {
  await page.locator('[data-grid-view-menu]').first().click();
  await expect(freezeSelect(page)).toBeHidden();
}

async function copied(page: Page): Promise<string> {
  await page.evaluate(() => navigator.clipboard.writeText('untouched'));
  await page.keyboard.press('Control+c');
  // The copy is made within the key press; the pause only lets the clipboard of the system take it.
  await page.waitForTimeout(500);

  return page.evaluate(() => navigator.clipboard.readText());
}

// fx-copy-after-freeze (stand, 25.12): the whole table went to the clipboard after the frozen columns were changed.
for (const table of [
  { kind: 'a wide table, its first columns frozen by default', numeric: 10, at: { row: 1, col: 2 }, column: 'M3', value: '3', choice: '4' },
  { kind: 'a narrow table, nothing frozen by default', numeric: 3, at: { row: 1, col: 2 }, column: 'NAME', value: '102', choice: '2' },
]) {
  test(`frozen columns changed in «View»: the chosen cell stays chosen and Ctrl+C gives it (${table.kind})`, async ({ page }) => {
    await open(page, 'light', table.numeric);
    await scrolledCell(page, table.at.row, table.at.col).click();
    await expect(formulaBar(page)).toContainText(table.column);

    await freezeAndCloseView(page, table.choice);

    await expect(formulaBar(page)).toContainText(table.column);
    expect((await copied(page)).trim()).toBe(table.value);
  });

  test(`frozen columns changed with no cell chosen: Ctrl+C leaves the clipboard as it was (${table.kind})`, async ({ page }) => {
    await open(page, 'light', table.numeric);

    await freezeAndCloseView(page, table.choice);

    expect(await copied(page)).toBe('untouched');
  });
}

/** Several cells, chosen as a person does it: a click and a click with Shift. */
async function chooseCells(page: Page, from: { row: number; col: number }, to: { row: number; col: number }): Promise<void> {
  await scrolledCell(page, from.row, from.col).click();
  await scrolledCell(page, to.row, to.col).click({ modifiers: ['Shift'] });
  await expect(page.locator('revo-grid .selection-border-range')).toBeVisible();
}

test('frozen columns changed in «View»: the chosen range stays chosen, is seen and Ctrl+C gives all of it', async ({ page }) => {
  await open(page);
  // M2 and M3 of two rows: they stay on the scrolled side when M1 becomes frozen too.
  await chooseCells(page, { row: 1, col: 1 }, { row: 2, col: 2 });
  const before = await copied(page);
  expect(before.trim().split('\n').map((line) => line.split('\t').length)).toEqual([2, 2]);

  await (await freeze(page)).selectOption('4');

  // Seen while the menu is open: a click outside the table (the one that closes the menu) takes the frame off, with any choice or none.
  await expect(page.locator('revo-grid revogr-viewport-scroll.rgCol .selection-border-range')).toBeVisible();
  await closeView(page);
  // The grid's own copy (the focus in the table) ends without a line break, ours with one.
  expect((await copied(page)).trim()).toBe(before.trim());
});

test('frozen columns changed through a chosen range: nothing stays chosen rather than one cell', async ({ page }) => {
  await open(page);
  // M1 and M2: the new edge goes between them, and the grid draws no range across it.
  await chooseCells(page, { row: 1, col: 0 }, { row: 2, col: 1 });

  await (await freeze(page)).selectOption('4');

  await expect(page.locator('revo-grid .selection-border-range')).toHaveCount(0);
  await closeView(page);
  expect(await copied(page)).toBe('untouched');
});

/*
 * F49: a click beside the table (its toolbar) took the frame off, though the cells stayed chosen and were copied. The frame is there exactly
 * where Ctrl+C gives these cells, and nothing but the copy acts on them.
 */
const anyFrame = (page: Page) => page.locator('revo-grid').locator('.selection-border-range, .ecr-kept-frame').filter({ visible: true });

async function chosenAndLeft(page: Page): Promise<{ box: { x: number; y: number; width: number; height: number } | null; text: string }> {
  await open(page);
  await chooseCells(page, { row: 1, col: 1 }, { row: 2, col: 2 });
  const box = await anyFrame(page).boundingBox();
  const text = (await copied(page)).trim();
  await freeze(page);
  await closeView(page);

  return { box, text };
}

test('F49: the frame of the chosen cells stays after a click in the toolbar and moves with them, and Ctrl+C gives them', async ({ page }) => {
  const before = await chosenAndLeft(page);

  await expect(anyFrame(page)).toHaveCount(1);
  expect(await anyFrame(page).boundingBox()).toEqual(before.box);
  expect((await copied(page)).trim()).toBe(before.text);

  const cell = scrolledCell(page, 1, 1);
  const offset = async (): Promise<number> => Math.round(((await anyFrame(page).boundingBox())?.x ?? -999) - ((await cell.boundingBox())?.x ?? 0));
  const start = await offset();
  await cell.hover();
  await page.mouse.wheel(60, 0);
  await expect.poll(async () => (await cell.boundingBox())?.x).not.toBe(before.box?.x);
  expect(await offset()).toBe(start);
  await expect(anyFrame(page)).toHaveCount(1);
});

test('F49: Delete pressed in the toolbar changes nothing in the chosen cells', async ({ page }) => {
  await chosenAndLeft(page);
  const shown = await scrolledCell(page, 1, 1).innerText();

  await page.keyboard.press('Delete');
  await page.waitForTimeout(1_500);

  expect(await patches(page)).toEqual([]);
  expect(await scrolledCell(page, 1, 1).innerText()).toBe(shown);
});

test('F49: no frame where Ctrl+C gives nothing, and only the new one after the next choice', async ({ page }) => {
  await chosenAndLeft(page);

  await page.evaluate(() => {
    const outside = document.createElement('button');
    outside.id = 'outside';
    outside.textContent = 'outside';
    outside.style.cssText = 'position:fixed;left:0;bottom:0;z-index:9999';
    document.body.append(outside);
  });
  await page.locator('#outside').click();
  await expect(anyFrame(page)).toHaveCount(0);
  expect(await copied(page)).toBe('untouched');

  // Back in the toolbar the same cells are copied again.
  await page.locator('[data-grid-view-menu]').first().focus();
  expect(await copied(page)).not.toBe('untouched');
  await expect(anyFrame(page)).toHaveCount(1);

  await scrolledCell(page, 0, 1).click();
  await expect(anyFrame(page)).toHaveCount(1);
  await expect(page.locator('.ecr-kept-frame')).toHaveCount(0);
});

test('F49: the frame is there after a click on plain text beside the cells and in an open menu, where Ctrl+C gives them too', async ({ page }) => {
  const before = await chosenAndLeft(page);

  await page.getByText(/grid\.status\.count/).first().click();
  expect(await page.evaluate(() => document.activeElement?.tagName)).toBe('BODY');
  expect((await copied(page)).trim()).toBe(before.text);
  await expect(anyFrame(page)).toHaveCount(1);

  await page.locator('[data-grid-view-menu]').first().click();
  await page.locator('[data-grid-view-dropdown] button').first().focus();
  expect((await copied(page)).trim()).toBe(before.text);
  await expect(anyFrame(page)).toHaveCount(1);
});

test('F49: a key of the table chooses another cell: one frame, on that cell, and Ctrl+C gives it', async ({ page }) => {
  await chosenAndLeft(page);

  await page.locator('revo-grid [tabindex="0"]').last().focus();
  await page.keyboard.press('Control+End');
  await expect(formulaBar(page)).toContainText('M10');
  await expect(page.locator('.ecr-kept-frame')).toHaveCount(0);
  await page.locator('[data-grid-view-menu]').first().click();
  await closeView(page);

  await expect(anyFrame(page)).toHaveCount(1);
  expect((await copied(page)).trim()).toBe('10');
});

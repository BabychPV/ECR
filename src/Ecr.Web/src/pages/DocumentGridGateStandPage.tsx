import type { JSX } from 'react';
import type { PatchCellStylesRequest } from '@/api/types';
import { DocumentGrid } from '@/features/grid/DocumentGrid';
import { compactSlice as compactOf } from '@/features/grid/sliceFetch';
import { requestCellNavigation, useCellNavigation } from '@/features/grid/cellNavigation';

/**
 * Стенд швидкого вводу у СПРАВЖНЬОМУ `DocumentGrid` (T5-01) для
 * `e2e/keyCommitGateLive.spec.ts`.
 *
 * ⛔ Навіщо, коли є `/_key-commit-gate`. Тестувальник (прохід 5, main c4d64f41)
 * бачив на 50–80 мс значення в чужому рядку й втрачене значення, а голий
 * RevoGrid на тому самому інтервалі був чистий (0 зі 100 прогонів, CPU ×4).
 * Різниця — усе, що `DocumentGrid` робить ПІСЛЯ фіксації: `afteredit` →
 * стан React → нове джерело сітки (перерендер `revo-grid` і редактора), PATCH,
 * колонки-замикання. Ці шляхи стенд із голим RevoGrid не відтворює взагалі.
 *
 * ⚠ Сервер — у браузері: `fetch` на адреси цього документа обслуговує
 * пам'ять стенда (зріз, PATCH із затримкою `?latency=`, мс), решта адрес — як
 * завжди. Отримані PATCH видно у `window.__standPatches` — мірило «значення
 * пішло на сервер», окремо від DOM.
 *
 * ⚠ Лише для DEV (`router.tsx`, `devRoutes`), як `/_key-commit-gate`.
 */
const StandDocumentId = 9_001;
const StandTableInstanceId = 9_001;
const StandPeriodKey = 202_609;
const StandUserId = 9_001;
export const StandRowCount = 8;

interface StandPatchRow {
  rowKey: string;
  cells: { columnCode: string; value: unknown }[];
}

interface StandWindow {
  __standPatches?: StandPatchRow[];
  /** integ-table-filter-sort: navigation to a stand row (as from Issues), `e2e/tableQueryFilterSort.spec.ts`. */
  __standNavigate?: (rowKey: string) => void;
  __standFetchInstalled?: boolean;
  /** Reads the page does not answer and the real API refused: without a session the refusal would lead to the login, in the middle of a test. */
  __standUnanswered?: string[];
}

const standWindow = window as unknown as StandWindow;

const stored = new Map<string, Record<string, unknown>>();

// L4: користувацький колір комірок ("{rowKey}:{columnCode}" → {backgroundHex, foregroundHex}).
const styles = new Map<string, { backgroundHex: string | null; foregroundHex: string | null; isBold: boolean }>();

// D-1: `?calc=1` додає обчислювану колонку TOTAL = 2 × QTY. Як на справжньому сервері, вона
// відстає від правки: слайс віддає TOTAL лише з ЗАВЕРШЕНОЇ задачі перерахунку (~1.5 с після PATCH).
const calcTotals = new Map<string, number>();
const CalcLagMs = 1_500;
let calcJobSeq = 0;
let calcJobDoneAt = 0;
let calcJobPending = false;

// L3: `?calc=periods` - задача формул документа повідомляє записані періоди (період правки серед них);
// `?calc=other` - записано лише в ІНШИЙ період (202610): зріз періоду правки перечитувати не треба.
const calcMode = (): string | null => new URLSearchParams(window.location.search).get('calc');
const calcEnabled = (): boolean => ['1', 'periods', 'other'].includes(calcMode() ?? '');
const OtherPeriodKey = 202_610;

/**
 * PSS-18: `?size=500x60` — таблиця бюджету `ФВ-14.29` (500 рядків × 60 колонок) у СПРАВЖНЬОМУ `DocumentGrid`: на ній
 * міряють, скільки коштує одна правка (модель рядків, `gridRowModels.ts`) під тротлінгом CPU.
 */
const wide = (): boolean => new URLSearchParams(window.location.search).get('size') === '500x60';
const WideExtraColumns = 58;
const WideRowCount = 500;

/**
 * fx-table-filter-freeze-counts: `?big=6430x60` — a long table for the filter (rows × columns), all values made up: K1-K3 are list
 * columns (K1 2 values, K2 12, K3 40), the rest numbers. `&groups=1` — every 50th row opens a group with a balance row at its end.
 */
const bigSize = (): { readonly rows: number; readonly columns: number } | null => {
  const found = /^(\d{1,5})x(\d{1,3})$/.exec(new URLSearchParams(window.location.search).get('big') ?? '');

  return found === null ? null : { rows: Number(found[1]), columns: Number(found[2]) };
};
const BigLists: readonly (readonly [string, (index: number) => number])[] = [
  ['K1', (i) => (i % 40 === 0 ? 2 : 1)],
  ['K2', (i) => 1 + ((i * 7) % 12)],
  ['K3', (i) => 1 + ((i * 13) % 40)],
];

function bigSlice(size: { readonly rows: number; readonly columns: number }): Record<string, unknown> {
  const groups = new URLSearchParams(window.location.search).get('groups') === '1';
  const numbers = Math.max(size.columns - BigLists.length - 2, 0);
  // `?confirm=1` - a change of QTY in the second row asks first (`e2e/clickAfterEnterLive.spec.ts`).
  const confirm = new URLSearchParams(window.location.search).get('confirm') === '1';

  return {
    cellConfirmations: confirm ? { 'R2:QTY': 'Outside the permit window' } : {}, cellPermissions: {}, cellStyles: {}, periodKey: StandPeriodKey, tableInstanceId: StandTableInstanceId,
    columns: [
      column('CODE', 0, 'String', true),
      column('QTY', 1, 'Decimal', false),
      ...BigLists.map(([code], i) => column(code, i + 2, 'Lookup', false)),
      ...Array.from({ length: numbers }, (_, i) => column(`D${String(i + 1)}`, i + 5, 'Decimal', false)),
    ],
    rows: Array.from({ length: size.rows }, (_, index) => {
      const rowKey = `R${String(index + 1)}`;
      const rowKind = groups && index % 50 === 0 ? 'Group' : groups && index % 50 === 49 ? 'Balance' : 'Item';
      const cells: Record<string, unknown> = { CODE: rowKey, QTY: String(index % 97) };
      if (rowKind === 'Item') for (const [code, valueOf] of BigLists) cells[code] = String(valueOf(index));
      for (let i = 0; i < numbers; i += 1) cells[`D${String(i + 1)}`] = String(index + i / 100);

      return { cells: { ...cells, ...stored.get(rowKey) }, isOrphaned: false, label: null, ordinal: index, rowKey, rowVersion: `v${String(index)}`, rowKind };
    }),
  };
}

/**
 * fx-head-preview-raw-codes: `?head=rows` (or `names`, rows with names) — a long table with added rows read by pages, as on the server:
 * its first page at once, the names of the registries after 0.7 s, every other page after 2.5 s (grey rows until then). All values are made up.
 */
const headMode = (): string | null => new URLSearchParams(window.location.search).get('head');
/** A page is shorter than the screen: grey rows are in view until the next pages come. */
const HeadPageRows = 10;
const HeadTotal = 400;
const HeadNames: Readonly<Record<string, readonly (readonly [number, string])[]>> = {
  REG7: [[7525, 'North field'], [7526, 'South field']],
  REG8: [[7528, 'Offshore'], [7529, 'Onshore']],
};
const after = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

function headSlice(rows: number, from = 0): Record<string, unknown> {
  const grouped = (one: Record<string, unknown>, more: Record<string, unknown>): Record<string, unknown> => ({ ...one, headerGroupId: 1, ...more });

  return {
    cellConfirmations: {}, cellPermissions: {}, cellStyles: {}, periodKey: StandPeriodKey, tableInstanceId: StandTableInstanceId,
    headerGroups: [{ id: 1, code: 'WHERE', parentId: null, ordinal: 1, label: 'Where it stands' }],
    columns: [
      grouped(column('REGION', 0, 'Lookup', false), { header: 'Region', lookupRegistryDefId: 7, widthPx: 160 }),
      grouped(column('PLACE', 1, 'Lookup', false), { header: 'On/Offshore', lookupRegistryDefId: 8 }),
      { ...column('NAME', 2, 'String', false), header: 'Name of the equipment' },
      { ...column('VOLUME', 3, 'Decimal', false, 't'), header: 'Volume', scale: 2 },
      { ...column('SINCE', 4, 'Date', false), header: 'In use since' },
      { ...column('ACTIVE', 5, 'Bool', false), header: 'Active' },
      ...Array.from({ length: 12 }, (_, i) => ({ ...column(`M${String(i + 1)}`, i + 6, 'Decimal', false), header: `Month ${String(i + 1)}` })),
    ],
    rows: Array.from({ length: rows }, (_, n) => from + n).map((i) => ({
      rowKey: `r${String(i + 1).padStart(4, '0')}`, rowKind: headMode() === 'names' ? 'Item' : 'Dynamic', label: headMode() === 'names' ? `Pump ${String(i + 1)}` : null,
      isOrphaned: false, ordinal: i, rowVersion: `v${String(i)}`,
      cells: {
        REGION: 7525 + (i % 2), PLACE: 7528 + (i % 2), NAME: `Pump ${String(i + 1)}`, VOLUME: `${String(i)}.5000000000`, SINCE: '2026-03-05T00:00:00', ACTIVE: i % 3 !== 0,
        ...Object.fromEntries(Array.from({ length: 12 }, (_, m) => [`M${String(m + 1)}`, String(i + m)])),
        ...stored.get(`r${String(i + 1).padStart(4, '0')}`),
      },
    })),
  };
}

function finishedJobStatus(): Record<string, unknown> {
  switch (calcMode()) {
    case 'periods':
      return { state: 'Succeeded', writtenCount: 3, writtenPeriods: [StandPeriodKey, OtherPeriodKey] };
    case 'other':
      return { state: 'Succeeded', writtenCount: 1, writtenPeriods: [OtherPeriodKey] };
    default:
      return { state: 'Succeeded' };
  }
}

function finishCalcJob(): void {
  for (const [rowKey, cells] of stored) {
    const qty = Number(cells['QTY']);
    if (Number.isFinite(qty)) calcTotals.set(rowKey, qty * 2);
  }
}

/**
 * ✎ e2e-gridrecalc-flake: чи завершилась задача — ЄДИНЕ рішення для стану задачі (`settle`, `GET jobs/{id}`) і для зрізу.
 * Раніше результат писав окремий `setTimeout(finishCalcJob, CalcLagMs)`, а стан «Succeeded» віддавався за `Date.now()`:
 * на завантаженому раннері таймер `settle` спрацьовував ДО таймера результату — сітка бачила «Succeeded», один раз
 * перечитувала зріз без TOTAL і більше не перечитувала (gridRecalcRefetchLive :36/:52 червоні з першого разу). Як на
 * справжньому сервері, результат записано ДО того, як задачу видно завершеною.
 */
function calcJobDone(): boolean {
  if (Date.now() < calcJobDoneAt) return false;
  if (calcJobPending) {
    calcJobPending = false;
    finishCalcJob();
  }
  return true;
}

function column(code: string, ordinal: number, dataType: string, isReadOnly: boolean, unitSymbol: string | null = null): Record<string, unknown> {
  return {
    code,
    dataType,
    defaultValue: null,
    displayFormat: null,
    header: code,
    id: ordinal + 1,
    isReadOnly,
    isRequired: false,
    isRequiredByMethodology: false,
    lookupRegistryDefId: null,
    ordinal,
    unitId: null,
    unitSymbol,
  };
}

/** `?headerFill=c6d9f1` — стиль шапки таблиці (`TableSliceDto.headerStyle`) для e2e шапки в Dark. */
function headerStyle(): Record<string, unknown> | undefined {
  const fill = /^[0-9a-f]{6}$/i.exec(new URLSearchParams(window.location.search).get('headerFill') ?? '')?.[0];

  if (fill === undefined) return undefined;

  return {
    isBold: false, isItalic: false, wrapText: false, foregroundArgb: null, horizontalAlign: null, verticalAlign: null,
    backgroundArgb: (0xff000000 | Number.parseInt(fill, 16)) | 0,
  };
}

function slice(): Record<string, unknown> {
  const big = bigSize();
  if (big !== null) return bigSlice(big);
  calcJobDone(); // зріз після завершення задачі — уже з її результатом, хоч би який таймер спрацював першим
  return {
    headerStyle: headerStyle(),
    cellConfirmations: {},
    cellPermissions: {},
    cellStyles: Object.fromEntries(styles),
    periodKey: StandPeriodKey,
    tableInstanceId: StandTableInstanceId,
    columns: [
      column('CODE', 0, 'String', true),
      // AU-13 N1: зі стилем шапки QTY має одиницю — рядок `.ecr-header-unit` на заливці перевіряє axe.
      column('QTY', 1, 'Decimal', false, headerStyle() === undefined ? null : 't'),
      ...(calcEnabled() ? [column('TOTAL', 2, 'Decimal', true)] : []),
      // `?text=1` — a text column, a yes/no column and a last number column beside QTY (`e2e/pasteAfterKeyLive.spec.ts`).
      ...(new URLSearchParams(window.location.search).get('text') === '1'
        ? [column('NOTE', 2, 'String', false), column('ACTIVE', 3, 'Bool', false), column('LAST', 4, 'Decimal', false)]
        : []),
      ...(wide() ? Array.from({ length: WideExtraColumns }, (_, i) => column(`D${String(i + 1)}`, i + 3, 'Decimal', false)) : []),
    ],
    rows: Array.from({ length: wide() ? WideRowCount : StandRowCount }, (_, index) => {
      const rowKey = `R${index + 1}`;

      return {
        cells: {
          CODE: rowKey,
          ...(wide() ? Object.fromEntries(Array.from({ length: WideExtraColumns }, (_, i) => [`D${String(i + 1)}`, String(index + i / 100)])) : {}),
          ...stored.get(rowKey),
          ...(calcEnabled() && calcTotals.has(rowKey) ? { TOTAL: calcTotals.get(rowKey) } : {}),
        },
        isOrphaned: false,
        label: null,
        ordinal: index,
        rowKey,
        rowVersion: `v${index}`,
        rowKind: 'Item',
      };
    }),
  };
}

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

function installStandServer(): void {
  if (standWindow.__standFetchInstalled === true) return;
  standWindow.__standFetchInstalled = true;
  standWindow.__standPatches = [];

  const latency = Number(new URLSearchParams(window.location.search).get('latency') ?? '30');
  const original = window.fetch.bind(window);

  window.fetch = async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.href : input.url;
    const path = new URL(url, window.location.origin).pathname;

    if (headMode() !== null) {
      const asked = new URL(url, window.location.origin).searchParams;
      const rowset = { totalRows: HeadTotal, rowsetToken: 'stand-1' };
      const part = (from: number, count: number): ReturnType<typeof compactOf> =>
        compactOf(headSlice(Math.max(0, Math.min(count, HeadTotal - from)), from) as unknown as Parameters<typeof compactOf>[0]);
      if (/\/tables\/\d+\/compact$/.test(path)) {
        await after(100);
        const paging = { cellBudget: 0, minRows: 0, maxRows: 2_000, pageRows: HeadPageRows };

        return json({ ...part(0, Math.min(Number(asked.get('rows')), HeadPageRows)), ...rowset, hasRowLabels: headMode() === 'names', paging });
      }
      if (/\/tables\/\d+\/rows$/.test(path)) {
        await after(2_500);
        const from = Number(asked.get('from'));
        const page = part(from, Number(asked.get('count')));

        return json({ from, page: { ...page, slice: { ...page.slice, columns: [] } }, ...rowset, rowsetChanged: false });
      }
      // The list of problems asks for the rows of a lost reference of the whole table (`lostRows.ts`): the stand has none.
      if (/\/tables\/\d+\/rows\/lost-references$/.test(path)) {
        const page = part(0, 0);

        return json({ total: 0, positions: [], page: { from: null, page: { ...page, slice: { ...page.slice, columns: [] } }, ...rowset, rowsetChanged: false } });
      }
      if (/\/tables\/\d+\/totals$/.test(path)) return json({ columns: {}, watermark: 'AAAAAAAAAAk=', ...rowset });
      if (/\/tables\/\d+\/rows\/by-keys$/.test(path)) {
        const wanted = (JSON.parse(String(init?.body)) as { rowKeys: string[] }).rowKeys;
        const page = compactOf(headSlice(HeadTotal) as unknown as Parameters<typeof compactOf>[0]);

        return json({ from: null, page: { ...page, slice: { ...page.slice, columns: [] }, rows: page.rows.filter((row) => wanted.includes(row.k)) }, ...rowset, rowsetChanged: false });
      }
      const registry = /\/registries\/(REG\d)\/entries$/.exec(path)?.[1];
      if (registry !== undefined) {
        await after(700);

        return json((HeadNames[registry] ?? []).map(([id, display]) => ({ id, code: display, display, validFrom: null, validTo: null, parentEntryId: null })));
      }
      if (/\/registries$/.test(path)) return json([7, 8].map((id) => ({ id, code: `REG${String(id)}`, nameL10n: { values: { en: `Registry ${String(id)}` } }, isTemporal: false })));
    }
    if (path === `/api/v1/documents/${StandDocumentId}/cells` && init?.method === 'PATCH') {
      const rows = (JSON.parse(String(init.body)) as { rows: StandPatchRow[] }).rows;
      standWindow.__standPatches?.push(...rows);
      for (const row of rows) {
        const cells = { ...stored.get(row.rowKey) };
        for (const cell of row.cells) cells[cell.columnCode] = cell.value;
        stored.set(row.rowKey, cells);
      }
      await new Promise((resolve) => setTimeout(resolve, latency));

      if (calcEnabled()) {
        calcJobSeq += 1;
        calcJobDoneAt = Date.now() + CalcLagMs;
        calcJobPending = true;
        const jobId = `StandRecalcJob#${String(calcJobSeq)}`;
        window.setTimeout(calcJobDone, CalcLagMs);

        return json({ appliedCells: rows.length, rowVersions: {}, validation: [], recalculationJobId: jobId });
      }

      return json({ appliedCells: rows.length, rowVersions: {}, validation: [] });
    }
    // ⚠ Без літерала адреси (як і нижче): шлях запису кольору перевіряє регулярка, не рядок.
    if (/\/documents\/\d+\/tables\/\d+\/cell-styles$/.test(path) && init?.method === 'PATCH') {
      // Фейк повторює КОНТРАКТ сервера (`PatchCellStylesRequest`, schema.d.ts), а не клієнтську вигадку:
      // без `periodKey` або з порожньою зміною — 422, як на справжньому сервері.
      const request = JSON.parse(String(init.body)) as Partial<PatchCellStylesRequest>;
      const items = request.items ?? [];
      const invalid =
        typeof request.periodKey !== 'number' ||
        (items.length === 0 && request.scope == null) ||
        items.length > 2000 ||
        (request.reset !== true && items.some((item) => item.backgroundHex == null && item.foregroundHex == null && item.isBold == null));
      if (invalid) return new Response(JSON.stringify({ errorCode: 'ECR-REQ-0422', title: 'Unprocessable' }), { status: 422, headers: { 'Content-Type': 'application/problem+json' } });

      const clearOrSet = (value: string | null | undefined, old: string | null): string | null =>
        value == null ? old : value === '' ? null : value;
      for (const item of items) {
        const key = `${item.rowKey}:${item.columnCode}`;
        const before = styles.get(key) ?? { backgroundHex: null, foregroundHex: null, isBold: false };
        const next =
          request.reset === true
            ? { backgroundHex: null, foregroundHex: null, isBold: false }
            : {
                backgroundHex: clearOrSet(item.backgroundHex, before.backgroundHex),
                foregroundHex: clearOrSet(item.foregroundHex, before.foregroundHex),
                isBold: item.isBold ?? before.isBold,
              };
        if (next.backgroundHex === null && next.foregroundHex === null && !next.isBold) styles.delete(key);
        else styles.set(key, next);
      }

      return json({ appliedCells: items.length, resetCells: 0 });
    }
    // ✎ perf phase 2 (CI e2e 48184407608): сітка після правки чекає задачу через `GET …/jobs/{id}/settle` — стенд моделює і його,
    // як сервер: тримає запит до кінця задачі (не довше `waitMs`) і віддає стан задачі разом зі станом розрахунку. Без цього
    // запит ішов на справжній API e2e-стенду, той відповідав 401 (сесії немає), і сторінка йшла на /login.
    if (/\/StandRecalcJob(%23|#)\d+\/settle$/.test(path)) {
      const waitMs = Number(new URL(url, window.location.origin).searchParams.get('waitMs') ?? '0');
      const left = Math.min(Math.max(calcJobDoneAt - Date.now(), 0), Number.isFinite(waitMs) ? waitMs : 0);
      if (left > 0) await new Promise((resolve) => setTimeout(resolve, left));
      const jobId = decodeURIComponent(path.split('/').at(-2) ?? '');
      return json({
        job: { jobId, percent: 100, ...(calcJobDone() ? finishedJobStatus() : { state: 'Running' }) },
        calcStatus: {
          documentId: StandDocumentId,
          periodKey: StandPeriodKey,
          year: null,
          calculatedAt: null,
          lastFailure: null,
          resultsStale: false,
          resultsStaleSince: null,
          resultsStaleUndetermined: null,
          activeJobs: [],
          staleMonths: [],
        },
      });
    }
    // ⚠ Без літерала адреси: сторож `EndpointCoverageTests` звіряє кожен шлях клієнта з сервером.
    if (/\/StandRecalcJob(%23|#)\d+$/.test(path)) {
      return json(calcJobDone() ? finishedJobStatus() : { state: 'Running' });
    }
    if (path === `/api/v1/documents/${StandDocumentId}/tables/${StandTableInstanceId}`) return json(slice());
    // ✎ perf-doc93: сітка читає компактну форму — стенд віддає її так само, як сервер (`CompactTableSliceDto.From`).
    if (path === `/api/v1/documents/${StandDocumentId}/tables/${StandTableInstanceId}/compact`) return json(compactOf(slice() as unknown as Parameters<typeof compactOf>[0]));
    // Rows by key: a save made while the refresh after a recalculation is on its way reads its row first (`missingRowKeys`: the loaded one is only
    // stale). The count and the token are those of the opened table, as from the server; others would drop the loaded pages.
    if (/\/tables\/\d+\/rows\/by-keys$/.test(path)) {
      const wanted = (JSON.parse(String(init?.body)) as { rowKeys: string[] }).rowKeys;
      const whole = compactOf(slice() as unknown as Parameters<typeof compactOf>[0]);

      return json({
        from: null, page: { ...whole, slice: { ...whole.slice, columns: [] }, rows: whole.rows.filter((row) => wanted.includes(row.k)) },
        totalRows: whole.rows.length, rowsetToken: '', rowsetChanged: false,
      });
    }
    // ⛔ `/me/preferences` теж свій: у e2e-стенді зі справжнім API сторінка поза сесією отримувала 401 →
    // редірект на /login, і сітка не з'являлась (dev-сервер без API цього не бачив: там 500 без редіректу).
    if (path === '/api/v1/registries' || path === '/api/v1/units' || path === '/api/v1/me/preferences') return json([]);

    // Saving one setting (pinned columns, widths) as well: the real API answers 401 here, and the page would go to /login. No literal
    // address: `EndpointCoverageTests` compares every path of the client with the server.
    if (/\/me\/preferences\/[^/]+$/.test(path)) return json({});

    // ⛔ `/me` теж свій: `DocumentGrid` читає профіль (`useLookupTargetsSource`, право `Registry.View` → цілі Lookup).
    // У e2e-стенді зі справжнім API сторінка поза сесією отримувала 401 → редірект на /login, сітка не з'являлась.
    // Профіль із глобальним `Registry.View` — шлях «як було» (спільні цілі Lookup, без `accessDocumentId`).
    if (path === '/api/v1/me') {
      return json({
        userId: StandUserId,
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

    const answer = await original(input, init);
    if (answer.status !== 401 || !path.startsWith('/api/')) return answer;
    (standWindow.__standUnanswered ??= []).push(`${init?.method ?? 'GET'} ${path}`);

    return new Response('{}', { status: 404, headers: { 'Content-Type': 'application/json' } });
  };
}

export function DocumentGridGateStandPage(): JSX.Element {
  installStandServer();
  const navigateTo = useCellNavigation();
  standWindow.__standNavigate = (rowKey) => requestCellNavigation({ tableDefId: StandTableInstanceId, rowKey, columnCode: 'QTY' });

  return (
    <div data-stand="document-grid-gate" style={{ width: bigSize() === null && headMode() === null ? 480 : '100%' }}>
      <DocumentGrid
        documentId={StandDocumentId}
        tableInstanceId={StandTableInstanceId}
        tableDefId={StandTableInstanceId}
        periodKey={StandPeriodKey}
        periodEnd={null}
        // A2: `?readonly=1` - сітка лише для читання (закритий період), `e2e/gridF2Live.spec.ts`.
        readOnly={new URLSearchParams(window.location.search).get('readonly') === '1'}
        allowsDynamicRows={headMode() !== null}
        maxDynamicRows={null}
        navigateTo={navigateTo}
      />
    </div>
  );
}

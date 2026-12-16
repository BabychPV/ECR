import { useSyncExternalStore } from 'react';
import { registerCellNavigator } from './cellNavigationPort';
import { viewportOfColumn } from './selection';

/**
 * Перехід від зауваження перевірки до комірки сітки (`ФВ-5.6`).
 *
 * ⛔ Панель зауважень (`ValidationPanel`) живе в чанку СТОРІНКИ, а сітки — у
 * лінивому чанку `SheetTables` (`D-132`: `RevoGrid` — 79 % ваги маршруту,
 * бюджет 250 КБ gzip). Прямого зв'язку між ними немає й бути не може: сітки
 * цільової таблиці в момент кліку може ще не існувати — вона монтується за
 * прокруткою (`SheetTables.tsx`) або лежить на іншому аркуші. Тому запит
 * переходу — у модульному сховищі, а не в пропі: сторінка кладе його сюди
 * (через `import()`, щоб цей модуль не потрапив у її чанк), `SheetTables`
 * монтує й прокручує слот таблиці, а сама сітка, дочекавшись зрізу, ставить
 * фокус на комірку й підсвічує її.
 *
 * ⚠ Запит ОДИН — останній. Новий клік замінює попередній, навіть якщо той ще
 * не доїхав: людина хоче туди, куди клацнула щойно, а не в чергу.
 */

/** Куди перейти: адреса зауваження як її віддає сервер (`ValidationFindingDto`). */
export interface CellNavigationTarget {
  readonly tableDefId: number;
  /**
   * Точний екземпляр таблиці, якщо відомий (утримана правка сітки, AN-28 P2-1);
   * без нього - перший екземпляр з `tableDefId` на аркуші.
   */
  readonly tableInstanceId?: number;
  /** `null` — зауваження до таблиці: перехід лише до неї самої. */
  readonly rowKey: string | null;
  /** `null` — зауваження до рядка: фокус на першу колонку даних. */
  readonly columnCode: string | null;
  /**
   * ✎ fx-live-b70-meds AC-2: `true` — сторінка лишається на місці, прокручується лише сітка до комірки («Go to» з Issues:
   * `keepInUpperThird` зсував усю сторінку на 251 px, шапка документа йшла за екран). Без прапора — як доти (банер рядків).
   */
  readonly keepPage?: boolean;
}

/**
 * Запит переходу з порядковим номером.
 *
 * ⚠ Номер — щоб повторний клік по ТОМУ САМОМУ зауваженню теж спрацював:
 * людина прокрутила геть і хоче назад. Порівняння за адресою сказало б
 * «це вже зроблено» і нічого не зробило б.
 */
export interface CellNavigationRequest extends CellNavigationTarget {
  readonly seq: number;
}

let current: CellNavigationRequest | null = null;
let sequence = 0;
const listeners = new Set<() => void>();

function notify(): void {
  for (const listener of listeners) listener();
}

/** Ставить запит переходу; попередній, недовиконаний, відкидається. */
export function requestCellNavigation(target: CellNavigationTarget): void {
  sequence += 1;
  current = {
    tableDefId: target.tableDefId,
    ...(target.tableInstanceId === undefined ? {} : { tableInstanceId: target.tableInstanceId }),
    rowKey: target.rowKey,
    columnCode: target.columnCode,
    ...(target.keepPage === true ? { keepPage: true } : {}),
    seq: sequence,
  };
  notify();
}

/** Поточний запит; `null` — переходити нікуди. */
export function currentCellNavigation(): CellNavigationRequest | null {
  return current;
}

/**
 * Позначає запит виконаним.
 *
 * ⚠ Лише якщо це ВСЕ ЩЕ той самий запит: сітка, що завершила старий перехід
 * після нового кліку, не має права стерти новий.
 */
export function completeCellNavigation(seq: number): void {
  if (current === null || current.seq !== seq) return;

  current = null;
  notify();
}

/** Скидає невиконаний запит: сторінка пішла, і пізніший монтаж не має «стрибати». */
export function clearCellNavigation(): void {
  if (current === null) return;

  current = null;
  notify();
}

export function subscribeCellNavigation(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/** Поточний запит переходу як стан React. */
export function useCellNavigation(): CellNavigationRequest | null {
  return useSyncExternalStore(subscribeCellNavigation, currentCellNavigation, currentCellNavigation);
}

/**
 * ✎ Огляд M4 (4): «перший рядок зрізу» — перехід до КОЛОНКИ без конкретного рядка (посилання на місяць річного
 * документа: колонка місяця). Ключ рядка з сервера такого вигляду мати не може (керівний символ).
 */
export const FirstRowKey = '\u0000first-row';

/** Координати комірки в ВІДРЕНДЕРЕНИХ колонках сітки (`x`) і рядках (`y`). */
export interface GridCellCoordinate {
  readonly x: number;
  readonly y: number;
}

/**
 * Координати адреси в сітці; `null` — рядка в зрізі немає.
 *
 * ⛔ `x` — індекс ВІДРЕНДЕРЕНОЇ колонки, а не `slice.columns`: коли є підписи
 * рядків, сітка вставляє колонку підпису ПЕРШОЮ (`DocumentGrid.gridColumns`),
 * і без зсуву фокус став би на колонку лівіше за адресу зауваження — той самий
 * клас дефекту, що аудит §10.1 закривав для вставки (`dataColumnIndexOf`).
 *
 * ⚠ Невідома колонка (перейменована у новій версії шаблону, прихована) — не
 * відмова, а перехід до рядка: рядок відомий, і показати його чесніше, ніж
 * нічого.
 */
export function cellCoordinateOf(
  slice: {
    readonly rows: readonly { readonly rowKey: string }[];
    readonly columns: readonly { readonly code: string }[];
  },
  hasRowLabelColumn: boolean,
  rowKey: string,
  columnCode: string | null,
): GridCellCoordinate | null {
  const y = rowKey === FirstRowKey ? (slice.rows.length > 0 ? 0 : -1) : slice.rows.findIndex((row) => row.rowKey === rowKey);
  if (y < 0) return null;

  const column = columnCode === null ? -1 : slice.columns.findIndex((c) => c.code === columnCode);
  const shift = hasRowLabelColumn ? 1 : 0;

  return { x: Math.max(0, column) + shift, y };
}

/** Те з API елемента `revo-grid`, чим користується перехід. */
interface RevoGridNavigable {
  componentOnReady?: () => Promise<unknown>;
  scrollToCoordinate?: (cell: { x?: number; y?: number }) => Promise<void>;
  /** Прокрутка до колонки за ІНДЕКСОМ в'юпорту `rgCol` (`scrollToCoordinate` — у пікселях). */
  scrollToColumnIndex?: (coordinate?: number) => Promise<void>;
  /** Прокрутка до рядка за ІНДЕКСОМ в'юпорту `rgRow`. */
  scrollToRow?: (coordinate?: number) => Promise<void>;
  setCellsFocus?: (start?: GridCellCoordinate, end?: GridCellCoordinate, colType?: string) => Promise<void>;
}

/**
 * Прокручує сітку до комірки й ставить на неї фокус RevoGrid.
 *
 * ⚠ Через публічні методи веб-компонента, а не через DOM комірки: RevoGrid
 * віртуалізує рядки, і комірки за межами видимого вікна в DOM просто немає.
 *
 * ⛔ `coordinate.x` - ГЛОБАЛЬНИЙ індекс колонки сітки; `pinnedStart` - скільки колонок закріплено зліва
 * (`frozenColumns.ts`). RevoGrid ставить фокус у координатах СВОГО в'юпорту: для закріпленої колонки
 * це `colPinStart` із `x` без змін, для решти - `rgCol` із `x - pinnedStart`; прокручується лише
 * `rgCol` (закріплені колонки не прокручуються, тож для них - тільки рядок).
 *
 * @returns `false`, якщо елемента сітки в контейнері немає.
 */
export async function revealGridCell(
  container: ParentNode,
  coordinate: GridCellCoordinate,
  pinnedStart = 0,
  /** ✎ integ-fx-grid-freshness AC-4: клавіша сітки (Home/End/PageDown) лишає сторінку на місці — без «верхньої третини». */
  upperThird = true,
  /** ✎ fx-live-b70-meds AC-2: «Go to» з Issues — сторінка не рухається, навіть якщо RevoGrid сам прокрутив її до рамки фокуса. */
  holdPage = false,
): Promise<boolean> {
  const grid = container.querySelector('revo-grid') as (Element & RevoGridNavigable) | null;
  if (grid === null) return false;
  const releaseHold = holdPage ? holdPageScroll(window) : null;

  const target = viewportOfColumn(coordinate.x, pinnedStart);
  const local: GridCellCoordinate = { x: target.x, y: coordinate.y };

  // ✎ Огляд b11 (F, c): новий стрибок скасовує фонового сторожа попереднього (D-461 крок за кроком).
  revealSeq += 1;
  const seq = revealSeq;

  await grid.componentOnReady?.();
  // ✎ Огляд M4 (4) / b11 (F): `scrollToCoordinate` RevoGrid приймає ПІКСЕЛІ (`viewport.scrollToCell` → `proxyScroll`), не
  // індекси: колонка за межами вікна (M10 із 12) не прокручувалась (e2e-stand 45310768143), а `{ y: rowIndex }` крутив
  // на rowIndex пікселів. За індексом прокручують `scrollToColumnIndex`/`scrollToRow` — і лише коли цілі у вікні немає
  // (a: видиму не смикаємо до краю). Сітка без цих методів (старі макети тестів) — як доти.
  const byIndex = grid.scrollToColumnIndex !== undefined || grid.scrollToRow !== undefined;
  // ⚠ Лише рядки ДАНИХ (`type="rgRow"`): рядок підсумків (`rowPinEnd`) має ті самі індекси з 0.
  const rowHidden = !cellVisible(grid, `revogr-data[type="rgRow"] [data-rgrow="${String(coordinate.y)}"]`, 'y');
  if (target.colType === 'colPinStart') {
    if (!byIndex) await grid.scrollToCoordinate?.({ y: coordinate.y });
    else if (rowHidden) await scrollRow(grid, coordinate.y);
    await grid.setCellsFocus?.(local, local, 'colPinStart');
  } else if (!byIndex) {
    await grid.scrollToCoordinate?.(local);
    await grid.setCellsFocus?.(local, local);
  } else {
    if (rowHidden) await scrollRow(grid, coordinate.y);
    const columnHidden = local.x > 0 && !cellVisible(grid, `[data-rgcol="${String(local.x)}"]`, 'x');
    if (columnHidden) await grid.scrollToColumnIndex?.(local.x);
    await grid.setCellsFocus?.(local, local);
    // (b) сторож — у фоні: фокус, вертикаль і завершення переходу не чекають на нього.
    if (columnHidden && grid.scrollToColumnIndex !== undefined) void keepColumnScrolled(grid, local.x, seq);
  }

  // ✎ fg6 F13: рядок, до якого перейшли, — у верхній третині вікна, а не на нижньому краї (людина: банер і сітка
  // «не мають займати все вікно»). Рамка фокуса RevoGrid (`revogr-focus`) з'являється після кадру.
  // ⚠ Не сам `revogr-focus`: його хост має нульовий прямокутник (top 0 — «уже вгорі»), і прокрутки не було
  // (доказ F13: y≈650 без змін). Ціль — підсвічена комірка переходу або видима рамка фокуса, інакше вся сітка.
  if (upperThird) keepInUpperThird(() => visibleTargetOf(grid));
  // ✎ doc-head-a2 (e2e 49833359649, sourceChangedAfterApproval «рік»: R40 — останні рядки, сітка 70vh виходить за низ вікна,
  // «Show rows» з Issues лишав комірку під краєм вікна, ratio 0): сторінка тримається, ЛИШЕ поки комірка й так видна; ні —
  // мінімальний зсув сторінки до комірки (не «верхня третина», шапка не йде за екран).
  if (releaseHold !== null) keepInWindow(() => visibleTargetOf(grid), releaseHold);

  return true;
}

/** Відступ від краю вікна для комірки, до якої довелося зсунути сторінку. */
const WindowEdgeGap = 16;

/** Скільки кадрів після переходу стежимо, щоб ціль лишилась у вікні (сітка домальовується, RevoGrid крутить рамку фокуса). */
const WindowWatchFrames = 45;

/**
 * ✎ doc-head-a2: кілька кадрів після переходу (рамка фокуса й підсвітка з'являються не одразу, сітка може домальовуватись — e2e
 * 49860262158: перша спроба ще бачила ціль поза вікном) — якщо ціль поза вікном (сітка вища за залишок вікна, рядок у її нижній
 * частині), утримання сторінки знімається і сторінка зсувається рівно настільки, щоб ціль стала у вікні з відступом. Видима
 * ціль — сторінка не рухається. Людина прокрутила сама — стеження знімається.
 */
export function keepInWindow(target: () => Element, release: () => void, win: Window = window): void {
  let frames = 0;
  let stopped = false;
  const userScroll = ['wheel', 'touchstart', 'keydown', 'mousedown'] as const;
  const stop = (): void => {
    stopped = true;
    for (const type of userScroll) win.removeEventListener?.(type, stop);
  };
  for (const type of userScroll) win.addEventListener?.(type, stop, { passive: true, once: true });
  const check = (): void => {
    if (stopped) return;
    frames += 1;
    const element = target();
    const rect = element.getBoundingClientRect();
    const height = win.innerHeight;
    if (height > 0 && (rect.width > 0 || rect.height > 0)) {
      const delta =
        rect.bottom > height
          ? Math.min(rect.bottom - height + WindowEdgeGap, rect.top - WindowEdgeGap)
          : rect.top < 0
            ? rect.top - WindowEdgeGap
            : 0;
      if (delta !== 0) {
        release();
        win.scrollBy({ top: delta });
      }
    }
    if (frames < WindowWatchFrames) win.requestAnimationFrame(check);
    else stop();
  };
  win.requestAnimationFrame(check);
}

/** Скільки після переходу сторінка утримується на місці. */
const HoldPageMs = 1500;

/**
 * ✎ fx-live-b70-meds AC-2: `RevogrFocus.componentDidRender` викликає `scrollIntoView({ block: 'nearest' })` рамки фокуса —
 * нативно зсуває СТОРІНКУ (live: +251 px, шапка документа йшла за екран). Сітка прокручується власним в'юпортом, тож
 * сторінку на час переходу вертаємо на збережену позицію. Людина, що прокрутила сама (колесо, дотик, клавіша, клік), —
 * важливіша: утримання знімається. Повертає функцію зняття.
 */
export function holdPageScroll(
  win: Pick<Window, 'scrollX' | 'scrollY' | 'scrollTo' | 'addEventListener' | 'removeEventListener'>,
  ms = HoldPageMs,
): () => void {
  const left = win.scrollX;
  const top = win.scrollY;
  const user = ['wheel', 'touchstart', 'keydown', 'mousedown'] as const;
  let timer = 0;
  const onScroll = (): void => {
    if (win.scrollX !== left || win.scrollY !== top) win.scrollTo({ left, top });
  };
  const release = (): void => {
    window.clearTimeout(timer);
    win.removeEventListener('scroll', onScroll);
    for (const type of user) win.removeEventListener(type, release);
  };
  win.addEventListener('scroll', onScroll, { passive: true });
  for (const type of user) win.addEventListener(type, release, { passive: true, once: true });
  timer = window.setTimeout(release, ms);

  return release;
}

const ColumnScrollChecks = 8;
const ColumnScrollCheckMs = 120;

/** Номер останнього стрибка — сторож старішого виходить (огляд b11, F c). */
let revealSeq = 0;

/** Рядок за індексом (`scrollToRow`); без методу — пікселі, як доти. */
async function scrollRow(grid: Element & RevoGridNavigable, row: number): Promise<void> {
  if (grid.scrollToRow !== undefined) await grid.scrollToRow(row);
  else await grid.scrollToCoordinate?.({ y: row });
}

/**
 * Чи відрендерена комірка/заголовок з цим індексом ЦІЛКОМ у видимому в'юпорті `rgCol` по осі (RevoGrid віртуалізує:
 * поза вікном її в DOM немає або вона в буфері за краєм). Невідомо (немає в'юпорту чи елемента) — «не видно».
 */
function cellVisible(grid: Element, selector: string, axis: 'x' | 'y'): boolean {
  const viewport = grid.querySelector('revogr-viewport-scroll.rgCol');
  const element = viewport?.querySelector(selector) ?? null;
  if (viewport === null || element === null) return false;
  const box = viewport.getBoundingClientRect();
  const own = element.getBoundingClientRect();
  if (own.width === 0 && own.height === 0) return false;

  return axis === 'x'
    ? own.left >= box.left - 1 && own.right <= box.right + 1
    : own.top >= box.top - 1 && own.bottom <= box.bottom + 1;
}

/**
 * ✎ Огляд M4 (4): RevoGrid скидає горизонтальну прокрутку в'юпорту `rgCol` на 0, коли сітка одразу після переходу
 * перемальовує колонки (підсвітка цілі — `cellProperties` колонок; e2e-stand: `scrollLeft` 0 через 300 мс після
 * переходу, хоча ручний `scrollToColumnIndex(9)` прокручує). Кілька коротких перевірок: скинуто — прокрутити знову.
 */
async function keepColumnScrolled(grid: Element & RevoGridNavigable, column: number, seq: number): Promise<void> {
  for (let attempt = 0; attempt < ColumnScrollChecks; attempt += 1) {
    await new Promise((resolve) => setTimeout(resolve, ColumnScrollCheckMs));
    if (seq !== revealSeq) return;
    const viewport = grid.querySelector('revogr-viewport-scroll.rgCol');
    if (viewport === null) return;
    if (viewport.scrollLeft === 0) await grid.scrollToColumnIndex?.(column);
  }
}

/** Перший видимий (з ненульовим прямокутником) кандидат на «рядок переходу»; інакше — сама сітка. */
function visibleTargetOf(grid: Element): Element {
  for (const selector of ['.ecr-cell-nav-target', 'revogr-focus .focused-cell', 'revogr-focus > *']) {
    const candidate = grid.querySelector(selector);
    if (candidate === null) continue;
    const rect = candidate.getBoundingClientRect();
    if (rect.width > 0 || rect.height > 0) return candidate;
  }

  return grid;
}


/**
 * Ставить елемент у верхню третину вікна в НАСТУПНОМУ кадрі (рамка фокуса RevoGrid з'являється після кадру).
 *
 * ✎ debt-1109 x7: раніше — повтор 40 кадрів поспіль: вибір таблиці (`navigate(?table=, replace)`) давав нову
 * `location.key`, і `<ScrollRestoration/>` робив `scrollTo(0, 0)` уже ПІСЛЯ фокуса. Тепер ключ відновлення — шлях
 * (`scrollRestorationKey`), зміна лише запиту прокрутку не скидає, і утримання не потрібне. Людина, що встигла
 * прокрутити сама (колесо, дотик, клавіша, клік), — важливіша: кадр скасовується.
 */
export function keepInUpperThird(target: () => Element): void {
  let frame = 0;
  const userScroll = ['wheel', 'touchstart', 'keydown', 'mousedown'] as const;
  const stop = (): void => {
    window.cancelAnimationFrame(frame);
    for (const type of userScroll) window.removeEventListener(type, stop);
  };
  for (const type of userScroll) window.addEventListener(type, stop, { passive: true, once: true });
  frame = window.requestAnimationFrame(() => {
    stop();
    scrollIntoUpperThird(target());
  });
}

/**
 * Прокручує СТОРІНКУ так, щоб верх елемента став на третину висоти вікна, — якщо він зараз не у верхніх 40 %
 * (або вище за край). Уже видимий угорі елемент не смикається.
 */
export function scrollIntoUpperThird(element: Element, win: Window = window): void {
  const height = win.innerHeight;
  if (height <= 0) return;

  const top = element.getBoundingClientRect().top;
  if (top >= 0 && top <= height * 0.4) return;

  win.scrollBy({ top: top - height / 3 });
}

/** Скільки тримається підсвітка цільової комірки. */
export const NavigationHighlightMs = 4000;

// ✎ b18 D-132: needsInputStore переходить сюди через порт без статичного імпорту цього модуля.
registerCellNavigator(requestCellNavigation);

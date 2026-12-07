import { isContainerRendered } from './containerRendered';
import { focusedCellOfEvent, type FocusedCell } from './selection';

/**
 * ✎ integ-fx-grid-freshness AC-4 (тестер A-15): Home/End/PageUp/PageDown/Ctrl+Home/Ctrl+End у сітці не працювали — RevoGrid 4.11
 * їх не знає (`KeyboardService`: стрілки, Tab, Enter, символи), і End/PageDown прокручували СТОРІНКУ. Тепер, як в Excel:
 *  - Home / End — перша / остання комірка рядка;
 *  - Ctrl+Home / Ctrl+End — перша / остання комірка таблиці;
 *  - PageUp / PageDown — на сторінку рядків (висота видимого вікна сітки) угору / вниз, у тій самій колонці.
 * Сторінка не прокручується (`preventDefault`). У відкритому редакторі клавіші — курсору тексту, як і доти.
 *
 * ⚠ Фокус DOM після кліку чи фіксації інколи лишається на `<body>` (RevoGrid гасить `mousedown`, `keyCommitGate.ts` T5-03),
 * а сітка однаково веде клавіатуру — тож клавіша з `<body>` належить сітці, з якою працювали останньою.
 */

const EditWrapper = '.edit-input-wrapper';

/** Скільки рядків у «сторінці», якщо висоти вікна сітки виміряти не вдалося. */
export const FallbackPageRows = 10;

/** Розмір сітки: рядки даних, колонки (глобально, разом із закріпленими) і рядків на сторінку. */
export interface GridExtent {
  readonly rows: number;
  readonly columns: number;
  readonly pageRows: number;
}

type NavKey = Pick<KeyboardEvent, 'key' | 'ctrlKey' | 'metaKey' | 'altKey' | 'shiftKey'>;

/** Куди веде клавіша від комірки фокуса; `null` — це не клавіша переходу сітки. */
export function keyNavTarget(event: NavKey, focus: FocusedCell, extent: GridExtent): FocusedCell | null {
  if (event.altKey || event.shiftKey || extent.rows <= 0 || extent.columns <= 0) return null;
  const ctrl = event.ctrlKey || event.metaKey;
  const lastRow = extent.rows - 1;
  const lastColumn = extent.columns - 1;
  const page = Math.max(1, extent.pageRows);

  switch (event.key) {
    case 'Home':
      return ctrl ? { rowIndex: 0, columnIndex: 0 } : { rowIndex: Math.min(focus.rowIndex, lastRow), columnIndex: 0 };
    case 'End':
      return ctrl ? { rowIndex: lastRow, columnIndex: lastColumn } : { rowIndex: Math.min(focus.rowIndex, lastRow), columnIndex: lastColumn };
    case 'PageDown':
      return ctrl ? null : { rowIndex: Math.min(lastRow, focus.rowIndex + page), columnIndex: Math.min(focus.columnIndex, lastColumn) };
    case 'PageUp':
      return ctrl ? null : { rowIndex: Math.max(0, focus.rowIndex - page), columnIndex: Math.min(focus.columnIndex, lastColumn) };
    default:
      return null;
  }
}

/** Скільки рядків видно у вікні сітки (рядок — `rowSize` пікселів). */
export function pageRowsOf(container: ParentNode, rowSize: number): number {
  const viewport = container.querySelector('revogr-viewport-scroll.rgCol');
  const height = viewport instanceof HTMLElement ? viewport.clientHeight : 0;
  if (height <= 0 || rowSize <= 0) return FallbackPageRows;

  return Math.max(1, Math.floor(height / rowSize) - 1);
}

interface GridKeyNavOptions {
  /** Розмір сітки зараз; `null` — зрізу ще немає. */
  readonly extent: () => GridExtent | null;
  /** Скільки колонок закріплено зліва (для координат `focuscell`). */
  readonly pinnedStart: () => number;
  /** Перейти до комірки (прокрутка + фокус RevoGrid). */
  readonly go: (cell: FocusedCell) => void;
}

/** Остання сітка сторінки, де була фокусована комірка чи клік (спільне для всіх встановлень). */
let lastFocusedGrid: object | null = null;

/** Встановлює Home/End/PageUp/PageDown на контейнері сітки; повертає відписку. */
export function installGridKeyNav(container: HTMLElement, options: GridKeyNavOptions): () => void {
  const doc = container.ownerDocument;
  const token = {};
  let focus: FocusedCell | null = null;
  let localActive = false;
  // ✎ integ-fx-grid-requests AC-5: «клавіші з <body> — її» лише в останньої сітки, де фокусувалась комірка (на сторінці їх кілька).
  const active = (): boolean => localActive && lastFocusedGrid === token;

  const onFocusCell = (event: Event): void => {
    const cell = focusedCellOfEvent((event as CustomEvent<unknown>).detail, options.pinnedStart());
    if (cell === null) return;
    focus = cell;
    localActive = true;
    lastFocusedGrid = token;
  };

  // Клік чи фокус поза сіткою (не `<body>`) — клавіші з `<body>` вже не її.
  const onOutside = (event: Event): void => {
    const target = event.target;
    if (target === doc.body || target === doc.documentElement) return;
    localActive = target instanceof Node && container.contains(target);
    if (localActive) lastFocusedGrid = token;
  };

  const onKeyDown = (event: KeyboardEvent): void => {
    if (event.defaultPrevented || event.isComposing || focus === null) return;
    const target = event.target;
    const inside = target instanceof Node && container.contains(target);
    const detached = target === doc.body || target === doc.documentElement;
    if (!inside && !(detached && active() && isContainerRendered(container))) return;
    if (target instanceof Element && target.closest(EditWrapper) !== null) return;
    if (container.querySelector(EditWrapper) !== null) return;

    const extent = options.extent();
    if (extent === null) return;
    const next = keyNavTarget(event, focus, extent);
    if (next === null) return;

    event.preventDefault();
    focus = next;
    options.go(next);
  };

  container.addEventListener('focuscell', onFocusCell);
  doc.addEventListener('mousedown', onOutside, true);
  doc.addEventListener('focusin', onOutside, true);
  doc.addEventListener('keydown', onKeyDown);

  return () => {
    container.removeEventListener('focuscell', onFocusCell);
    doc.removeEventListener('mousedown', onOutside, true);
    doc.removeEventListener('focusin', onOutside, true);
    doc.removeEventListener('keydown', onKeyDown);
  };
}

/**
 * Ширини колонок зберігаються **для користувача і таблиці** (`ФВ-14.29`).
 *
 * ⚠ Оператор відкриває ту саму таблицю щоранку і щоразу підганяє під себе три
 * колонки: назву ширшою, службові вужчими. Ширини, які не переживають
 * перезавантаження, — це та сама робота двісті разів на рік.
 *
 * ⛔ `D-201`: ширини — на КОРИСТУВАЧА і ВИЗНАЧЕННЯ таблиці (`tableDefId`), на
 * сервері (`BE-20`, ключ `grid.columnWidths.{tableDefId}`); `localStorage` —
 * лише кеш першого рендера. Ключ — визначення, а не екземпляр: екземпляр
 * новий на кожен період, і ширини губилися б щомісяця. Компроміс названо в
 * `D-201`: ширини однакові на всіх робочих місцях користувача.
 *
 * Збереження — `features/preferences/columnWidthsSync.ts` (`useColumnWidths`);
 * тут лишилися типова ширина і розбір події RevoGrid.
 */

/** Ширина за замовчуванням, якщо збереженої немає. */
export const DefaultColumnWidth = 140;

/**
 * Початкова ширина колонки: користувацька (D-201) → шаблонна `WidthPx`
 * (D-234) → типова. Користувацька лише перекриває шаблонну, не змінює її.
 */
export function columnWidth(
  userWidth: number | undefined,
  templateWidth: number | null | undefined,
  headerName?: string,
): number {
  if (userWidth !== undefined) return userWidth;

  return Math.max(templateWidth ?? DefaultColumnWidth, headerWordMinWidth(headerName), headerTwoLineMinWidth(headerName));
}

/** Ширина літери назви колонки (px, жирний шрифт шапки) і поля клітинки з обох боків. */
const HeaderCharWidth = 8.5;
const HeaderCellPadding = 28;
/** Стеля: дуже довге слово обрізається трикрапкою, а не розпирає колонку. */
const HeaderWordMaxWidth = 160;

/**
 * ✎ doc-header-1366-3 (Water Report): шаблонна ширина ~80 px різала назви місяців («Febru…», «Septe…»). Колонка не вужча
 * за найдовше слово своєї назви (власна ширина користувача - понад усе).
 */
export function headerWordMinWidth(headerName: string | undefined): number {
  const longest = (headerName ?? '').split(/\s+/).reduce((max, word) => Math.max(max, word.length), 0);
  if (longest === 0) return 0;

  return Math.min(HeaderWordMaxWidth, Math.ceil(longest * HeaderCharWidth + HeaderCellPadding));
}

/** Назви довші за це (двомовні: «Остаток на начало года, м3 / Rest of water…») показуються у два рядки, а колонка ширшає під них. */
const LongHeaderChars = 24;
const TwoLineHeaderMaxWidth = 200;

/**
 * ✎ doc-header-1366-4 (AC-3, Water Report): назва «Остаток на начало года, м3 / Rest of…» в колонці ~108 px читалась як «Остаток н…».
 * Довга назва (> 24 знаків) йде у два рядки шапки (CSS `-webkit-line-clamp: 2`), колонка - під два рядки, до стелі 200 px.
 */
export function headerTwoLineMinWidth(headerName: string | undefined): number {
  const length = (headerName ?? '').length;
  if (length <= LongHeaderChars) return 0;

  return Math.min(TwoLineHeaderMaxWidth, Math.ceil((length * HeaderCharWidth) / 2 + HeaderCellPadding));
}

/** Колонка назв рядків: типова ширина (мінімум), крок клавіатури, стеля - частка ширини сітки, запас під значок/поля клітинки. */
const RowLabelMin = 260;
const RowLabelKeyStep = 16;
const RowLabelMaxShare = 0.6;
const RowLabelCellExtra = 56;

function clampRowLabel(px: number, gridWidth: number): number {
  const max = gridWidth > 0 ? Math.max(RowLabelMin, Math.floor(gridWidth * RowLabelMaxShare)) : Number.POSITIVE_INFINITY;

  return Math.round(Math.min(max, Math.max(RowLabelMin, px)));
}

/** ✎ doc-header-1366-4 (AC-4): клавіатурний крок ширини колонки назв рядків (±16 px, не менше типової, не більше 60 % сітки). */
export function stepRowLabelWidth(current: number, direction: 1 | -1, gridWidth: number): number {
  return clampRowLabel(current + direction * RowLabelKeyStep, gridWidth);
}

/** Ширина під найдовшу назву (px тексту + запас), у межах [типова, 60 % сітки]. */
export function fitRowLabelWidth(longestTextPx: number, gridWidth: number): number {
  return clampRowLabel(Math.ceil(longestTextPx) + RowLabelCellExtra, gridWidth);
}

/**
 * Розбирає подію зміни ширини RevoGrid.
 *
 * ⛔ Розбір винесено в чисту функцію навмисно. Подія типізована як
 * `unknown`-словник, і перевірити її на змонтованому веб-компоненті в jsdom
 * дорого — а помилка тут мовчазна: ширини просто не зберігаються, і ніхто
 * ніколи не дізнається, чому.
 */
export function widthsFromEvent(detail: unknown): Record<string, number> {
  if (typeof detail !== 'object' || detail === null) return {};

  const widths: Record<string, number> = {};

  // RevoGrid віддає словник «індекс колонки → опис колонки».
  for (const column of Object.values(detail as Record<string, unknown>)) {
    if (typeof column !== 'object' || column === null) continue;

    const { prop, size } = column as { prop?: unknown; size?: unknown };

    if (typeof prop === 'string' && typeof size === 'number' && size > 0) {
      widths[prop] = size;
    }
  }

  return widths;
}

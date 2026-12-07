import { useState, type KeyboardEvent } from 'react';
import { InputBase, type MantineThemeComponents } from '@mantine/core';

/**
 * Поведінка списків і меню (P-1206-FULL-UI-PASS, G3: A-09, C-06, C-07).
 *
 * 1. **Тема: прокрутка сторінки закриває відкритий список/меню/поповер** (A-09, C-06). Floating UI тримає
 *    випадне вікно біля кнопки, тож під час прокрутки воно їхало разом із нею й лягало під фіксовану
 *    верхню смугу або над нею. Прийом — подія `wheel` у `clickOutsideEvents`: Mantine вже слухає ці
 *    події на `document` і закриває лише ті вікна, ПОЗА якими сталася подія. Прокрутка всередині самого
 *    списку чи над його кнопкою вікно не закриває; клік і дотик — як і були.
 *    ⚠ `Menu` має власний перелік (`mousedown`, `touchstart`, `keydown`), тож його задано окремо —
 *    інакше тема перекрила б `keydown`, яким меню закривається при наборі поза ним.
 * 2. **За згодою екрана (`useSearchSelect`): Enter бере перший збіг, Esc повертає текст пошуку** (C-07).
 *    ⛔ НЕ типовий проп теми (огляд картки 07.12). `selectFirstOptionOnChange` тримає підсвічену опцію за
 *    ІНДЕКСОМ, і Enter клацає те, що там зараз: у списках, які фільтрує сервер із затримкою (комірка-довідник,
 *    `ColumnDefPicker`), Enter до відповіді брав застарілий рядок, а після — з `allowDeselect` за замовчуванням
 *    знімав чинне значення (поле ставало порожнім). Тому лише там, де перелік фільтрує сам клієнт і чинне
 *    значення не знімається Enter-ом. Esc — власним станом пошуку, без штучного `blur`: той запускав `onBlur`
 *    кожного поля (позначка «торкнулись», збереження) посеред правки.
 */

/** Події, на які відкрите випадне вікно закривається, якщо сталися поза ним і поза його кнопкою. */
export const PopoverDismissEvents: string[] = ['mousedown', 'touchstart', 'wheel'];

/** Те саме для `Menu`: його власний перелік Mantine (`keydown` — набір поза меню) плюс прокрутка. */
export const MenuDismissEvents: string[] = ['mousedown', 'touchstart', 'keydown', 'wheel'];

/** Пропи `Select` з пошуком по переліку клієнта: Enter — перший збіг, Esc — назад до обраного. */
export interface SearchSelectProps {
  readonly searchable: true;
  readonly searchValue: string;
  readonly onSearchChange: (search: string) => void;
  readonly onKeyDown: (event: KeyboardEvent<HTMLInputElement>) => void;
  readonly selectFirstOptionOnChange: true;
  readonly allowDeselect: false;
}

/**
 * Пошук у `Select`, який фільтрує клієнт (C-07).
 *
 * ⚠ Лише для переліку, що вже весь на клієнті: індекс підсвіченої опції тоді відповідає тому, що бачить людина.
 * `allowDeselect: false` — Enter на чинному значенні його не знімає (знімати — `clearable`, якщо екран дозволяє).
 * Esc повертає текст пошуку до підпису обраного (або порожнечі); фокус і `onBlur` поля не чіпаються.
 */
export function useSearchSelect(
  data: readonly { readonly value: string; readonly label: string }[],
  value: string | null,
): SearchSelectProps {
  const label = data.find((option) => option.value === value)?.label ?? '';
  const [state, setState] = useState({ label, search: label });

  // Обране змінилося ззовні (вибір, скидання форми, дані доїхали) — пошук показує його підпис.
  let search = state.search;
  if (state.label !== label) {
    search = label;
    setState({ label, search: label });
  }

  return {
    searchable: true,
    searchValue: search,
    onSearchChange: (next) => setState({ label, search: next }),
    onKeyDown: (event) => {
      if (event.key === 'Escape' && !event.nativeEvent.isComposing) setState({ label, search: label });
    },
    selectFirstOptionOnChange: true,
    allowDeselect: false,
  };
}

/** Частина `theme.components` — розгортається в `theme.ts` поруч з іншими типовими пропами. */
export const menuDefaults = {
  Popover: { defaultProps: { clickOutsideEvents: PopoverDismissEvents } },
  Menu: { defaultProps: { clickOutsideEvents: MenuDismissEvents } },
  // ⚠ `size: 'sm'` — те, що стояло в `theme.ts` до цієї картки: розгортання після нього заміняє весь запис.
  Select: { defaultProps: { size: 'sm' } },
  /*
   * ⛔ Не прибирати як «порожній» (D-132, замір 06.12). Ядро полів (`Input`/`InputBase`) жило у вхідному чанку лише
   * завдяки рідному `NativeSelect` перемикача мови (C-13 його прибрав). Без посилання тут Rollup виносить ядро в окремі
   * файли, і кожен маршрут із полем платить за зайві файли (~+0.8 КБ gzip; `ReportDatasetEditorPage` за межею 250 КБ).
   * Той самий прийом, що `SelectChunkAnchor` у `UserAccessEditor.tsx`.
   */
  InputBase: InputBase.extend({}),
} satisfies MantineThemeComponents;

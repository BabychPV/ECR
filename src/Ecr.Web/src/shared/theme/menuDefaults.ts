import type { KeyboardEvent } from 'react';
import { InputBase, type MantineThemeComponents } from '@mantine/core';

/**
 * Поведінка списків і меню за замовчуванням (P-1206-FULL-UI-PASS, G3: A-09, C-06, C-07).
 *
 * ⛔ Тут, у темі, а не на кожному екрані: Mantine-меню й списків у застосунку сотні, і точкова правка
 * закрила б ті три, які встиг побачити тестер, а решта поводилась би по-старому.
 *
 * 1. **Прокрутка сторінки закриває відкритий список/меню/поповер** (A-09, C-06). Floating UI тримає
 *    випадне вікно біля кнопки, тож під час прокрутки воно їхало разом із нею й лягало під фіксовану
 *    верхню смугу або над нею. Прийом — подія `wheel` у `clickOutsideEvents`: Mantine вже слухає ці
 *    події на `document` і закриває лише ті вікна, ПОЗА якими сталася подія. Прокрутка всередині самого
 *    списку (довгий перелік опцій) чи над його кнопкою вікно не закриває; клік і дотик — як і були.
 *    ⚠ `Menu` має власний перелік (`mousedown`, `touchstart`, `keydown`), тож його задано окремо —
 *    інакше тема перекрила б `keydown`, яким меню закривається при наборі поза ним.
 *    Тягнення смуги прокрутки — `mousedown` на `html`, його Mantine і так рахує кліком поза вікном.
 * 2. **Enter вибирає єдиний (перший) збіг** у Select/MultiSelect з пошуком (C-07): без підсвіченої опції
 *    Enter не робив нічого, і «набрав → Enter» лишав поле порожнім. `selectFirstOptionOnChange`
 *    підсвічує перший збіг щойно набраного тексту, Enter бере саме його.
 *    ⚠ Не для `Autocomplete`: там текст і є значенням, і Enter не має підміняти набране підказкою.
 * 3. **Esc прибирає набраний текст пошуку** (C-07): Mantine лише закривав список, а набране лишалось
 *    у полі поруч зі старим значенням. Тепер Esc повертає поле до обраного значення (або порожнечі) —
 *    рівно те, що Mantine робить на `blur`, але фокус лишається в полі.
 */

/** Події, на які відкрите випадне вікно закривається, якщо сталися поза ним і поза його кнопкою. */
export const PopoverDismissEvents: string[] = ['mousedown', 'touchstart', 'wheel'];

/** Те саме для `Menu`: його власний перелік Mantine (`keydown` — набір поза меню) плюс прокрутка. */
export const MenuDismissEvents: string[] = ['mousedown', 'touchstart', 'keydown', 'wheel'];

/**
 * Esc у полі пошуку Select/MultiSelect: скинути набраний текст до обраного значення.
 *
 * ⚠ Через `focusout`, а не власний стан: текст пошуку живе всередині Mantine, і єдиний його шлях
 * «повернутись до обраного» — обробник `onBlur` компонента (`Select`: підпис обраної опції;
 * `MultiSelect`: порожньо). Подію отримує лише React-обробник поля; справжній фокус не рухається,
 * тож людина далі пише в тому самому полі (наступний символ знову відкриє список).
 * Поле лише для читання (Select без пошуку) не чіпаємо — там нема що скидати.
 */
export function resetSearchOnEscape(event: KeyboardEvent<HTMLInputElement>): void {
  if (event.key !== 'Escape' || event.nativeEvent.isComposing) return;

  const input = event.currentTarget;
  if (input.readOnly || input.disabled || input.value === '') return;

  input.dispatchEvent(new FocusEvent('focusout', { bubbles: true, relatedTarget: null }));
}

const comboboxSearch = {
  selectFirstOptionOnChange: true,
  onKeyDown: resetSearchOnEscape,
};

/** Частина `theme.components` — розгортається в `theme.ts` поруч з іншими типовими пропами. */
export const menuDefaults = {
  Popover: { defaultProps: { clickOutsideEvents: PopoverDismissEvents } },
  Menu: { defaultProps: { clickOutsideEvents: MenuDismissEvents } },
  // ⚠ `size: 'sm'` — те, що стояло в `theme.ts` до цієї картки: розгортання після нього заміняє весь запис.
  Select: { defaultProps: { size: 'sm', ...comboboxSearch } },
  MultiSelect: { defaultProps: comboboxSearch },
  /*
   * ⛔ Не прибирати як «порожній» (D-132, замір 06.12). Ядро полів (`Input`/`InputBase`) жило у вхідному чанку лише
   * завдяки рідному `NativeSelect` перемикача мови (C-13 його прибрав). Без посилання тут Rollup виносить ядро в окремі
   * файли, і кожен маршрут із полем платить за зайві файли (~+0.8 КБ gzip; `ReportDatasetEditorPage` за межею 250 КБ).
   * Той самий прийом, що `SelectChunkAnchor` у `UserAccessEditor.tsx`.
   */
  InputBase: InputBase.extend({}),
} satisfies MantineThemeComponents;

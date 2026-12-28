import { useState, type KeyboardEvent } from 'react';
import { InputBase, type MantineThemeComponents } from '@mantine/core';
import { popoverRoom } from './popoverRoom';

/**
 * Behaviour of lists and menus (P-1206-FULL-UI-PASS, G3: A-09, C-06, C-07).
 *
 * 1. **Theme: scrolling the page closes an open list/menu/popover** (A-09, C-06). Floating UI keeps
 *    the dropdown next to its button, so during scrolling it travelled with it and ended up under the fixed
 *    top bar or above it. The technique is the `wheel` event in `clickOutsideEvents`: Mantine already listens to these
 *    events on `document` and closes only those dropdowns OUTSIDE which the event happened. Scrolling inside the
 *    list itself or over its button does not close the dropdown; click and touch — as before.
 *    ⚠ `Menu` has its own list (`mousedown`, `touchstart`, `keydown`), so it is set separately —
 *    otherwise the theme would override `keydown`, with which the menu closes on typing outside it.
 * 2. **By the screen's consent (`useSearchSelect`): Enter takes the first match, Esc restores the search text** (C-07).
 *    ⛔ NOT a default theme prop (card review 07.12). `selectFirstOptionOnChange` keeps the highlighted option
 *    by INDEX, and Enter clicks whatever is there now: in lists that the server filters with a delay (a registry cell,
 *    `ColumnDefPicker`), Enter before the response took a stale row, and after it — with the default `allowDeselect`
 *    cleared the current value (the field became empty). Hence only where the list is filtered by the client itself and the current
 *    value is not cleared by Enter. Esc works through its own search state, without an artificial `blur`: that triggered `onBlur`
 *    of each field (the "touched" flag, saving) in the middle of an edit.
 */

/** Events on which an open dropdown closes if they happen outside it and outside its button. */
export const PopoverDismissEvents: string[] = ['mousedown', 'touchstart', 'wheel'];

/** The same for `Menu`: its own Mantine list (`keydown` — typing outside the menu) plus scrolling. */
export const MenuDismissEvents: string[] = ['mousedown', 'touchstart', 'keydown', 'wheel'];

/** `Select` props with search over the client's list: Enter — first match, Esc — back to the selected one. */
export interface SearchSelectProps {
  readonly searchable: true;
  readonly searchValue: string;
  readonly onSearchChange: (search: string) => void;
  readonly onKeyDown: (event: KeyboardEvent<HTMLInputElement>) => void;
  readonly selectFirstOptionOnChange: true;
  readonly allowDeselect: false;
}

/**
 * Search in a `Select` that the client filters (C-07).
 *
 * ⚠ Only for a list that is already entirely on the client: the index of the highlighted option then matches what the person sees.
 * `allowDeselect: false` — Enter on the current value does not clear it (clearing is `clearable`, if the screen allows).
 * Esc restores the search text to the label of the selected option (or to empty); focus and the field's `onBlur` are not touched.
 */
export function useSearchSelect(
  data: readonly { readonly value: string; readonly label: string }[],
  value: string | null,
): SearchSelectProps {
  const label = data.find((option) => option.value === value)?.label ?? '';
  const [state, setState] = useState({ label, search: label });

  // The selection changed from outside (choice, form reset, data arrived) — the search shows its label.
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

/** Part of `theme.components` — expanded in `theme.ts` next to other default props. */
export const menuDefaults = {
  // `Menu`, `Select` and the other lists open a `Popover` too, so the height of all of them is limited here (`popoverRoom.ts`).
  Popover: { defaultProps: { clickOutsideEvents: PopoverDismissEvents, middlewares: popoverRoom } },
  Menu: { defaultProps: { clickOutsideEvents: MenuDismissEvents } },
  // ⚠ `size: 'sm'` — what stood in `theme.ts` before this card: an expansion after it replaces the whole entry.
  Select: { defaultProps: { size: 'sm' } },
  /*
   * ⛔ Do not remove as "empty" (D-132, measurement 06.12). The field core (`Input`/`InputBase`) lived in the entry chunk only
   * thanks to the native `NativeSelect` of the language switcher (C-13 removed it). Without a reference here Rollup moves the core into separate
   * files, and every route with a field pays for extra files (~+0.8 KB gzip; `ReportDatasetEditorPage` beyond the 250 KB limit).
   * The same technique as `SelectChunkAnchor` in `UserAccessEditor.tsx`.
   */
  InputBase: InputBase.extend({}),
} satisfies MantineThemeComponents;

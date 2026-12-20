import type { ColumnDataSchemaModel, EditorBase, HyperFunc, VNode } from '@revolist/revogrid';
import { t } from '@/shared/i18n';
import { announceExplicitCommit } from './editorTouched';

/**
 * Grid cell list editor: search, arrows, Enter — for `Lookup`, `Bool`
 * and `Unit` (`X-13`, `R-01`).
 *
 * ⛔ What was broken. Three editors were a bare `<select>` saving on
 * `onChange` (`LookupCellEditor`, `BoolCellEditor`), and `autoFocus` in a RevoGrid
 * VNode does not work — focus stayed on the grid. The very first Down arrow, with which the
 * person wanted to LOOK at the options, changed the `<select>` value, `onChange`
 * saved it at once and closed the editor: the choice was made by accident, not
 * deliberately. There was no search at all — the customer's reference holds up to 50,000 entries
 * (`RegistriesController`), and scrolling through them with an arrow is impossible. The unit
 * (`Unit`) had no editor at all: a text field where `kg` can be typed
 * but not saved ("expects the identifier").
 *
 * ⚠ Now there is one rule for all three types: arrows only MOVE the selection,
 * Enter (or Tab, or a click) confirms the value, Escape cancels (it is
 * handled by the grid itself: `KeyboardService` in edit mode). Typing is
 * a case-insensitive search by label and hint.
 *
 * ⛔ Why the DOM is built by hand rather than with VNodes in `render`. RevoGrid
 * redraws `revogr-edit` only when ITS properties change; the editor
 * state (search string, highlighted option) lives in a closure, and there is no way to change it
 * on each keystroke through `render`. So `render` gives only an empty
 * carrier node, and the list and field are mounted into it in `componentDidRender` —
 * by the pure function `mountListEditor`, which can be tested in jsdom without the
 * grid.
 */

/** Choice option. `value: null` — "clear the cell". */
export interface ListOption {
  readonly value: string | null;
  readonly label: string;
  /** Second, dimmed part of the row (record code, unit dimension). */
  readonly hint?: string | undefined;
}

/** Where the editor takes options from at the moment of opening. */
interface ListSource {
  /** Options; `null` — still loading. */
  readonly options: readonly ListOption[] | null;
}

/** How many options to show at once. */
export const MaxShownOptions = 50;

/** How much space under the field is needed for the list to open downward, not upward. */
const ListMinSpacePx = 220;

/** What the mounted editor knows. */
interface MountListEditorProps {
  readonly options: readonly ListOption[] | null;
  /** Current cell value (as a string) — the selection starts from it. */
  readonly selected: string | null;
  /** The first character with which the person started editing — the start of the search. */
  readonly initialQuery: string;
  /** Search field label for the screen reader. */
  readonly ariaLabel: string;
  /** Choice confirmation. `viaTab` — go to the next cell instead of staying. */
  readonly onCommit: (value: string | null, viaTab: boolean) => void;
}

/** Mounted editor: only clean up after itself. */
interface MountedListEditor {
  readonly input: HTMLInputElement;
  /** The option list — in `document.body`, not inside `host`. */
  readonly list: HTMLUListElement;
  destroy(): void;
}

let listIds = 0;

/**
 * Mounts the search field and the option list into `host`.
 *
 * ⚠ Focus moves to the field AFTER the current frame (`setTimeout(0)`) — the same
 * technique as in RevoGrid's built-in `TextEditor` (`await timeout()`): at the moment of
 * `componentDidRender` the node is not yet attached to the visible tree, and `focus()`
 * without deferral silently does nothing. That is exactly why `autoFocus` in the VNode
 * did not work.
 */
export function mountListEditor(host: HTMLElement, props: MountListEditorProps): MountedListEditor {
  const listId = `ecr-list-editor-${String(++listIds)}`;
  const doc = host.ownerDocument;

  const input = doc.createElement('input');
  input.type = 'text';
  input.className = 'ecr-list-editor-input';
  input.setAttribute('role', 'combobox');
  input.setAttribute('aria-autocomplete', 'list');
  input.setAttribute('aria-expanded', 'true');
  input.setAttribute('aria-controls', listId);
  input.setAttribute('aria-label', props.ariaLabel);
  input.placeholder = t('grid.listSearchPlaceholder');
  input.autocomplete = 'off';
  input.value = props.initialQuery;

  const list = doc.createElement('ul');
  list.id = listId;
  list.className = 'ecr-list-editor-list';
  list.setAttribute('role', 'listbox');

  host.replaceChildren(input);

  /*
   * ⛔ The list — in `document.body`, not under the field. The editor node lives
   * inside the RevoGrid data window, which clips everything beyond its bounds
   * (`overflow: hidden`) and is shifted by `transform` on scroll — so
   * `position: fixed` there would be computed from the shifted ancestor. Live on the stand
   * this gave two visible options out of four in a table with three rows.
   * So the list is moved to the top level and bound to the field by coordinates.
   */
  doc.body.append(list);

  const place = (): void => {
    const box = input.getBoundingClientRect();
    const viewHeight = doc.defaultView?.innerHeight ?? 0;
    const below = viewHeight - box.bottom;

    list.style.position = 'fixed';
    list.style.left = `${String(Math.round(box.left))}px`;
    list.style.minWidth = `${String(Math.round(box.width))}px`;

    // ⚠ At the bottom of the screen the list opens UPWARD: otherwise the options would end up
    // beyond the window edge, out of the person's reach.
    if (below < ListMinSpacePx && box.top > below) {
      list.style.top = '';
      list.style.bottom = `${String(Math.round(viewHeight - box.top))}px`;
    } else {
      list.style.bottom = '';
      list.style.top = `${String(Math.round(box.bottom))}px`;
    }
  };

  place();

  // ⚠ Scrolling of any ancestor (grid, page) shifts the field — the list follows
  // it. `capture`, because the scroll event does not bubble.
  const view = doc.defaultView;
  view?.addEventListener('scroll', place, true);
  view?.addEventListener('resize', place);

  let shown: readonly ListOption[] = [];
  let active = -1;

  /** Whether the person has already chosen something — otherwise Tab just moves on, changing nothing. */
  let touched = props.initialQuery.length > 0;

  const optionId = (index: number): string => `${listId}-${String(index)}`;

  const paintActive = (): void => {
    for (const [index, node] of [...list.querySelectorAll<HTMLLIElement>('[role="option"]')].entries()) {
      const isActive = index === active;
      node.setAttribute('aria-selected', String(isActive));
      node.classList.toggle('ecr-list-editor-active', isActive);
      if (isActive) node.scrollIntoView?.({ block: 'nearest' });
    }

    if (active >= 0) input.setAttribute('aria-activedescendant', optionId(active));
    else input.removeAttribute('aria-activedescendant');
  };

  const note = (text: string): HTMLLIElement => {
    const item = doc.createElement('li');
    item.className = 'ecr-list-editor-note';
    item.setAttribute('role', 'presentation');
    item.textContent = text;

    return item;
  };

  const paint = (keepSelected: boolean): void => {
    if (props.options === null) {
      shown = [];
      active = -1;
      list.replaceChildren(note(t('grid.listLoading')));
      list.setAttribute('aria-busy', 'true');
      paintActive();

      return;
    }

    list.removeAttribute('aria-busy');

    // ⚠ "Clear" (`value: null`) — only over an empty search: a person
    // typing "gas" is looking for gas, not a way to erase the cell.
    const matched =
      input.value.trim().length === 0
        ? props.options
        : filterOptions(withoutClear(props.options), input.value);
    shown = matched.slice(0, MaxShownOptions);

    const items: HTMLLIElement[] = shown.map((option, index) => {
      const item = doc.createElement('li');
      item.id = optionId(index);
      item.className = 'ecr-list-editor-option';
      item.setAttribute('role', 'option');
      item.dataset['value'] = option.value ?? '';

      const label = doc.createElement('span');
      label.className = 'ecr-list-editor-label';
      label.textContent = option.label;
      item.append(label);
      // PA4-U-03: a label truncated with an ellipsis stays fully accessible.
      item.title = option.hint !== undefined && option.hint.length > 0 ? `${option.label} (${option.hint})` : option.label;

      if (option.hint !== undefined && option.hint.length > 0) {
        const hint = doc.createElement('span');
        hint.className = 'ecr-list-editor-hint';
        hint.textContent = option.hint;
        item.append(hint);
      }

      // ⚠ `mousedown` is suppressed: otherwise the field would lose focus before `click`,
      // and the grid would close the editor without ever learning of the choice. `mouseup` —
      // too: the list is outside `revo-grid`, and the grid would take the button release as
      // a "click outside the table" and drop focus (`revo-grid.mouseupHandle`).
      item.addEventListener('mousedown', (event) => event.preventDefault());
      item.addEventListener('mouseup', (event) => event.preventDefault());
      item.addEventListener('click', () => props.onCommit(option.value, false));

      return item;
    });

    const extra: HTMLLIElement[] = [];
    if (matched.length === 0) extra.push(note(t('grid.listNothingFound')));
    if (matched.length > shown.length) {
      // ⛔ The rest does not vanish silently: a person seeing 50 out of 50,000 must know
      // that narrowing the search is the way, not "no such record".
      extra.push(note(t('grid.listMore', { count: matched.length - shown.length })));
    }

    list.replaceChildren(...items, ...extra);

    const selectedIndex = keepSelected
      ? shown.findIndex((option) => (option.value ?? null) === props.selected)
      : -1;

    active = shown.length === 0 ? -1 : selectedIndex >= 0 ? selectedIndex : 0;
    paintActive();
  };

  const move = (delta: number): void => {
    if (shown.length === 0) return;

    touched = true;
    active = Math.min(shown.length - 1, Math.max(0, (active < 0 ? 0 : active) + delta));
    paintActive();
  };

  const onKeyDown = (event: KeyboardEvent): void => {
    if (event.isComposing) return;

    switch (event.key) {
      case 'ArrowDown':
        event.preventDefault();
        move(1);
        return;
      case 'ArrowUp':
        event.preventDefault();
        move(-1);
        return;
      case 'PageDown':
        event.preventDefault();
        move(10);
        return;
      case 'PageUp':
        event.preventDefault();
        move(-10);
        return;
      case 'Enter': {
        // ⚠ Enter with no option at all (empty search, nothing found) saves
        // nothing: otherwise "not found" would silently erase the cell.
        event.preventDefault();
        event.stopPropagation();
        const option = shown[active];
        if (option !== undefined) props.onCommit(option.value, false);
        return;
      }
      case 'Tab': {
        // ⚠ Tab confirms ONLY a deliberate choice (typing or arrows): tabbing
        // through a cell does not mean overwriting it. The move to the
        // next cell itself is done by the grid (`KeyboardService`, edit mode).
        const option = shown[active];
        if (touched && option !== undefined) props.onCommit(option.value, true);
        return;
      }
      default:
    }
  };

  const onInput = (): void => {
    touched = true;
    paint(false);
  };

  input.addEventListener('keydown', onKeyDown);
  input.addEventListener('input', onInput);

  paint(props.initialQuery.length === 0);

  const focusTimer = setTimeout(() => input.focus(), 0);

  return {
    input,
    list,
    destroy(): void {
      clearTimeout(focusTimer);
      view?.removeEventListener('scroll', place, true);
      view?.removeEventListener('resize', place);
      list.remove();
      input.removeEventListener('keydown', onKeyDown);
      input.removeEventListener('input', onInput);
    },
  };
}

/**
 * Options containing EVERY query word in the label or hint.
 *
 * ⚠ Case- and word-order-insensitive: "gas nat" finds "Natural
 * gas". An empty query — all options in their order.
 *
 * ⚠ Lower case is computed once per options array (`WeakMap`), not on
 * each keystroke: 50,000 reference entries would be 50,000 `toLowerCase()` per
 * character, and that is exactly what would be felt as typing lag.
 */
export function filterOptions(options: readonly ListOption[], query: string): readonly ListOption[] {
  const words = query.trim().toLowerCase().split(/\s+/).filter((word) => word.length > 0);
  if (words.length === 0) return options;

  const haystacks = haystacksOf(options);

  return options.filter((_, index) => {
    const text = haystacks[index] ?? '';

    return words.every((word) => text.includes(word));
  });
}

const haystackCache = new WeakMap<readonly ListOption[], readonly string[]>();

const withoutClearCache = new WeakMap<readonly ListOption[], readonly ListOption[]>();

/**
 * Options without "Clear" (`value: null`) — the same array for the same
 * options.
 *
 * ⚠ Perf: a new array on each keystroke made `haystackCache` (keyed by array)
 * useless — lower case of 50,000 entries was recomputed on every character.
 */
function withoutClear(options: readonly ListOption[]): readonly ListOption[] {
  const known = withoutClearCache.get(options);
  if (known !== undefined) return known;

  const filtered = options.filter((option) => option.value !== null);
  withoutClearCache.set(options, filtered);

  return filtered;
}

function haystacksOf(options: readonly ListOption[]): readonly string[] {
  const known = haystackCache.get(options);
  if (known !== undefined) return known;

  const built = options.map((option) => `${option.label} ${option.hint ?? ''}`.toLowerCase());
  haystackCache.set(options, built);

  return built;
}

/** Cell value as a string: `5`, `'5'` and `true` — what options are compared with. */
function valueText(value: unknown): string | null {
  if (value === null || value === undefined) return null;

  const text = String(value).trim();

  return text.length === 0 ? null : text;
}

/**
 * RevoGrid editor factory for one options source.
 *
 * @param source Options AT THE MOMENT OF OPENING: the reference may have arrived after
 * the columns were built, and the editor must see the fresh list, not the old one.
 * @param toSelected How a model value becomes an option string (`true` → `'true'`).
 */
export function createListCellEditor(
  source: () => ListSource,
  ariaLabel: string,
  toSelected: (value: unknown) => string | null = valueText,
) {
  return (
    column: ColumnDataSchemaModel,
    save: (value?: unknown, preventFocus?: boolean) => void,
  ): EditorBase => {
    let mounted: MountedListEditor | null = null;

    const editor: EditorBase = {
      render(h: HyperFunc<VNode>): VNode {
        return h('div', { class: 'ecr-list-editor' });
      },

      componentDidRender(): void {
        if (mounted !== null || !(editor.element instanceof HTMLElement)) return;

        const current = toSelected(column.value);

        // ⚠ Editing started with a letter — `editCell.val` carries exactly it, not
        // the cell value. So typing immediately becomes a search, as in Excel.
        const started = editor.editCell?.val;
        const initialQuery =
          typeof started === 'string' && started !== String(column.value ?? '') ? started : '';

        mounted = mountListEditor(editor.element, {
          options: source().options,
          selected: current,
          initialQuery,
          ariaLabel,
          onCommit: (value, viaTab) => {
            announceExplicitCommit(mounted?.input);
            mounted?.input.blur();
            save(value ?? '', viaTab);
          },
        });
      },

      // ⚠ The field drops focus before closing — the same protection against scroll
      // "jumps" as in the built-in `TextEditor.beforeDisconnect`.
      beforeDisconnect(): void {
        mounted?.input.blur();
      },

      disconnectedCallback(): void {
        mounted?.destroy();
        mounted = null;
      },
    };

    return editor;
  };
}

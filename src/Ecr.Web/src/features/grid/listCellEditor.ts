import type { ColumnDataSchemaModel, EditorBase, HyperFunc, VNode } from '@revolist/revogrid';
import { announceExplicitCommit } from './editorTouched';
import { listEditorPiece, type ListEditorPiece } from './gridPieces';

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
 * by the pure function `mountListEditor` (`listEditorField.ts`), which can be tested in jsdom without the
 * grid.
 */

/** Choice option. `value: null` — "clear the cell". */
export interface ListOption {
  readonly value: string | null;
  readonly label: string;
  /** Second, dimmed part of the row (record code, unit dimension). */
  readonly hint?: string | undefined;
  /** Found by it, not shown: the code of a unit, which files and formulas use. */
  readonly code?: string | undefined;
}

/** Where the editor takes options from at the moment of opening. */
interface ListSource {
  /** Options; `null` — still loading. */
  readonly options: readonly ListOption[] | null;
}

/** What stands in the cell: the field with its list, or the bare field while the list is being loaded. */
interface MountedEditor {
  readonly input: HTMLInputElement;
  destroy(): void;
}

/** A field that only keeps what is typed; there is nothing to choose from yet, so Enter does nothing. */
function plainField(host: HTMLElement, ariaLabel: string, query: string): MountedEditor {
  const input = host.ownerDocument.createElement('input');
  input.type = 'text';
  input.className = 'ecr-list-editor-input';
  input.setAttribute('aria-label', ariaLabel);
  input.setAttribute('aria-busy', 'true');
  input.autocomplete = 'off';
  input.value = query;
  input.addEventListener('keydown', (event) => {
    if (event.key !== 'Enter' || event.isComposing) return;
    event.preventDefault();
    event.stopPropagation();
  });
  host.replaceChildren(input);
  const focusTimer = setTimeout(() => input.focus(), 0);

  return { input, destroy: () => clearTimeout(focusTimer) };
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
    let mounted: MountedEditor | null = null;
    let closed = false;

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

        const host = editor.element;
        const open = (piece: ListEditorPiece, query: string): void => {
          mounted = piece.mountListEditor(host, {
            options: source().options,
            selected: current,
            initialQuery: query,
            ariaLabel,
            onCommit: (value, viaTab) => {
              announceExplicitCommit(mounted?.input);
              mounted?.input.blur();
              save(value ?? '', viaTab);
            },
          });
        };

        const ready = listEditorPiece.now();
        if (ready !== null) {
          open(ready, initialQuery);
          return;
        }

        // The grid asks for the list as soon as it is on the screen, so this is a cell opened in the first moment. ⛔ Nothing typed is lost: a field of
        // the same look takes it, and it becomes the search when the list is here.
        const waiting = plainField(host, ariaLabel, initialQuery);
        mounted = waiting;
        void listEditorPiece.get().then((piece) => {
          if (piece === null || closed) return;
          waiting.destroy();
          open(piece, waiting.input.value);
        });
      },

      // ⚠ The field drops focus before closing — the same protection against scroll
      // "jumps" as in the built-in `TextEditor.beforeDisconnect`.
      beforeDisconnect(): void {
        mounted?.input.blur();
      },

      disconnectedCallback(): void {
        closed = true;
        mounted?.destroy();
        mounted = null;
      },
    };

    return editor;
  };
}

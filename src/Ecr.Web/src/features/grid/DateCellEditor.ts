import type { ColumnDataSchemaModel, EditorBase, HyperFunc, VNode } from '@revolist/revogrid';
import { t } from '@/shared/i18n';
import { dateOnlyOf } from './cellValue';
import { announceExplicitCommit } from './editorTouched';

/**
 * Editor for `CellDataType.Date` cells — a date field with a calendar (`R-02`).
 *
 * ⛔ Until now a date was edited with a plain text field: the person had to know
 * the storage format (`2026-09-15`), and any other notation (`15.09.2026`)
 * was rejected by the server. Now it is `<input type="date">`: the browser itself draws the field in
 * the person's locale and opens a calendar, and the value always arrives in the format
 * `yyyy-MM-dd` that the server accepts.
 *
 * ⚠ A native element, not the Mantine `DatePicker`: that lives in the React tree, while the
 * RevoGrid editor lives in the web component tree, and moving Mantine there
 * would mean a second React root on every editor opening. The native field
 * gives the calendar, keyboard and locale without a single kilobyte in the grid chunk.
 *
 * ⚠ Confirmation is Enter or Tab (as in the grid's text editor), and also
 * picking a day in the calendar with the mouse: a `change` not preceded by a
 * key press is exactly a click in the calendar. Typing digits also produces `change` on
 * every complete date, and saving on each of them is not allowed — the person is still typing.
 */
export function createDateCellEditor() {
  return (
    column: ColumnDataSchemaModel,
    save: (value?: unknown, preventFocus?: boolean) => void,
  ): EditorBase => {
    let input: HTMLInputElement | null = null;
    let lastKeyAt = 0;
    let focusTimer: ReturnType<typeof setTimeout> | null = null;

    /** `false` — saving refused (the typed date is incomplete or does not exist), the editor stays open. */
    const commit = (viaTab: boolean): boolean => {
      if (input === null) return false;

      // ⛔ A1-02: an incompletely typed or non-existent date (`31.02`, day only) gives `value === ''` — saving
      // such a "value" would silently ERASE the cell. A refusal with an explanation instead of saving.
      if (input.validity.badInput) {
        input.setCustomValidity(t('dates.incomplete'));
        input.setAttribute('aria-invalid', 'true');
        input.reportValidity();
        return false;
      }

      announceExplicitCommit(input);
      input.blur();
      save(input.value, viaTab);
      return true;
    };

    // The person edits the date after a refusal — the refusal is cleared until they confirm again.
    const onInput = (): void => {
      if (input === null) return;
      input.setCustomValidity('');
      input.removeAttribute('aria-invalid');
    };

    const onKeyDown = (event: KeyboardEvent): void => {
      lastKeyAt = Date.now();
      if (event.isComposing) return;

      if (event.key === 'Enter') {
        event.preventDefault();
        event.stopPropagation();
        commit(false);
      } else if (event.key === 'Tab') {
        // Refused — focus stays in the field and does not move to the next cell.
        if (!commit(true)) event.preventDefault();
      }
    };

    const onChange = (): void => {
      if (Date.now() - lastKeyAt > PickerChangeWindowMs) commit(false);
    };

    const editor: EditorBase = {
      render(h: HyperFunc<VNode>): VNode {
        return h('div', { class: 'ecr-date-editor' });
      },

      componentDidRender(): void {
        if (input !== null || !(editor.element instanceof HTMLElement)) return;

        input = editor.element.ownerDocument.createElement('input');
        input.type = 'date';
        input.className = 'ecr-date-editor-input';
        input.setAttribute('aria-label', t('grid.dateEditorLabel'));

        // ⚠ An edit started with a digit is not carried into the field: `type="date"`
        // does not accept a partial value, and `input.value = '2'` would give an empty field
        // the same way — only silently. The field opens with the cell's current date.
        input.value = dateOnlyOf(column.value) ?? '';

        input.addEventListener('keydown', onKeyDown);
        input.addEventListener('change', onChange);
        input.addEventListener('input', onInput);
        editor.element.replaceChildren(input);

        // ⚠ The same deferred focus as in RevoGrid's `TextEditor`.
        focusTimer = setTimeout(() => input?.focus(), 0);
      },

      // AN-39/L8-07: a click outside the editor (`applyOnClose`) takes the value from here; without
      // this the typed date was lost (the grid got `undefined`).
      //
      // ⛔ A1-02: an incompletely typed date is `undefined` (the cell stays as it was), not `''`, which would erase it.
      getValue(): string | undefined {
        if (input === null || input.validity.badInput) return undefined;

        return input.value;
      },

      beforeDisconnect(): void {
        input?.blur();
      },

      disconnectedCallback(): void {
        if (focusTimer !== null) clearTimeout(focusTimer);
        input?.removeEventListener('keydown', onKeyDown);
        input?.removeEventListener('change', onChange);
        input?.removeEventListener('input', onInput);
        input = null;
      },
    };

    return editor;
  };
}

/**
 * How long after the last key `change` is still considered a result of typing, not
 * a click in the calendar.
 */
export const PickerChangeWindowMs = 300;

import { t } from '@/shared/i18n';
import { createListCellEditor, type ListOption } from './listCellEditor';

/**
 * Editor of a boolean cell (`CellDataType.Bool`, `V-07`, `X-13`).
 *
 * ⛔ `V-07`: until then `Bool` was edited with a text field, and any unrecognized
 * text became `false`. A list does not let you enter what does not exist.
 *
 * ✎ `X-13`: the list was a `<select>` saving on `onChange` — the first arrow
 * immediately saved and closed the editor. Now it is a shared list editor
 * (`listCellEditor.ts`): arrows move, Enter or click confirms, typing
 * `y`/`n` searches "Yes"/"No". The labels are the grid's own keys, not the keys of the
 * version-comparison screen, from which they were borrowed until then.
 *
 * ⚠ Three options, not two: "not filled in" is a separate state (`coerce`: empty
 * does not become `false`), and a checkbox would not show it.
 */
export function createBoolCellEditor() {
  return createListCellEditor(() => ({ options: boolOptions() }), t('grid.boolEditorLabel'), (value) => {
    const flag = boolOf(value);

    return flag === null ? null : String(flag);
  });
}

function boolOptions(): readonly ListOption[] {
  return [
    { value: null, label: t('grid.listClear') },
    { value: 'true', label: t('grid.boolYes') },
    { value: 'false', label: t('grid.boolNo') },
  ];
}

/**
 * Display of a boolean cell outside editing: "Yes"/"No" in the interface language.
 *
 * ⚠ A value that is not boolean (unrecognized text awaiting server
 * rejection) is shown as is — the operator must see what exactly they entered.
 */
export function boolCellDisplay(value: unknown): string {
  const flag = boolOf(value);
  if (flag === true) return t('grid.boolYes');
  if (flag === false) return t('grid.boolNo');

  return value === null || value === undefined ? '' : String(value);
}

/** The model's boolean value; the grid may hold both `true` and `'true'`. */
function boolOf(value: unknown): boolean | null {
  if (typeof value === 'boolean') return value;
  if (value === 'true') return true;
  if (value === 'false') return false;

  return null;
}

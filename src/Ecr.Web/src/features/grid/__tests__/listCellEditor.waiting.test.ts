import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import type { ColumnDataSchemaModel, EditCell, EditorBase } from '@revolist/revogrid';
import { listEditorPiece, type ListEditorPiece } from '../gridPieces';
import { createListCellEditor } from '../listCellEditor';
import * as listEditorField from '../listEditorField';

/**
 * A list cell opened before the list itself (a lazy part of the grid, chunk budget) has come: what is typed meanwhile becomes the search and
 * Enter chooses nothing yet. That a part could not be loaded is said by `lazyPiece`.
 */
const Options = [
  { value: '1', label: 'Natural gas' },
  { value: '2', label: 'Diesel fuel' },
];
let arrive: (piece: ListEditorPiece | null) => void = () => undefined;

function openCell(save: (value?: unknown, preventFocus?: boolean) => void): EditorBase {
  const editor = createListCellEditor(() => ({ options: Options }), 'Fuel')({ value: '1' } as unknown as ColumnDataSchemaModel, save);
  editor.editCell = { val: 'd' } as unknown as EditCell;
  const host = document.createElement('div');
  document.body.append(host);
  editor.element = host;
  editor.componentDidRender?.();
  return editor;
}
const fieldOf = (editor: EditorBase): HTMLInputElement => editor.element?.querySelector('input') as HTMLInputElement;
const enter = (field: HTMLInputElement): void => void field.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
const settled = (): Promise<void> => new Promise((resolve) => setTimeout(resolve, 0));

beforeEach(() => {
  vi.spyOn(listEditorPiece, 'now').mockReturnValue(null);
  vi.spyOn(listEditorPiece, 'get').mockReturnValue(
    new Promise((resolve) => {
      arrive = resolve;
    }),
  );
});
afterEach(() => {
  vi.restoreAllMocks();
  document.body.replaceChildren();
});

it('what is typed before the list is here becomes its search', async () => {
  const save = vi.fn();
  const editor = openCell(save);

  const waiting = fieldOf(editor);
  expect(waiting.value).toBe('d');
  waiting.value = 'die';
  enter(waiting);
  expect(save).not.toHaveBeenCalled();

  arrive(listEditorField);
  await settled();
  expect(document.querySelector('[role="listbox"]')).not.toBeNull();
  expect(fieldOf(editor).value).toBe('die');
  enter(fieldOf(editor));
  expect(save).toHaveBeenCalledWith('2', false);
});

it('a cell closed meanwhile gets no list', async () => {
  const editor = openCell(vi.fn());
  editor.disconnectedCallback?.();

  arrive(listEditorField);
  await settled();
  expect(document.querySelector('[role="listbox"]')).toBeNull();
});

it('the list cannot be loaded: the field keeps what was typed', async () => {
  const editor = openCell(vi.fn());

  arrive(null);
  await settled();
  expect(fieldOf(editor).value).toBe('d');
  expect(document.querySelector('[role="listbox"]')).toBeNull();
});

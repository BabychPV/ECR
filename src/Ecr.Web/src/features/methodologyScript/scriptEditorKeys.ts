import type { MonacoModule } from '../expressions/monaco';

/** F400: how the list and its card behave under the keyboard (mock-up A). */

type Editor = ReturnType<MonacoModule['editor']['create']>;

/** The part of Monaco's list that knows whether its card is shown. ⚠ Not a public interface: everything is optional, the e2e guards it. */
interface SuggestController {
  dispose(): void;
  readonly widget?: { readonly value?: { _isDetailsVisible?(): boolean; _setDetailsVisible?(value: boolean): void } };
}

let cardShown = true;

/**
 * The card stands beside the list from the first time: without it nobody learns why a thing is grey, and a screen reader reads the
 * card only while it is shown. Whoever hides it (Ctrl+Space) keeps it hidden.
 *
 * ⚠ Monaco has one memory for all editors of the page, so the choice is lent on focus and taken back: the formula editor stays as it was.
 */
export function keepCardOpen(editor: Editor): void {
  let others = false;
  const list = (): NonNullable<SuggestController['widget']>['value'] =>
    editor.getContribution<SuggestController>('editor.contrib.suggestController')?.widget?.value;

  editor.onDidFocusEditorWidget(() => {
    others = list()?._isDetailsVisible?.() ?? false;
    list()?._setDetailsVisible?.(cardShown);
  });
  editor.onDidBlurEditorWidget(() => {
    cardShown = list()?._isDetailsVisible?.() ?? cardShown;
    list()?._setDetailsVisible?.(others);
  });
}

/**
 * Tab inserts the chosen entry while the list is open and indents while one writes; after Escape it leaves the editor, until
 * something is typed or clicked. Ctrl+M switches this for good, as everywhere in Monaco.
 */
export function tabLeavesAfterEscape(editor: Editor, escape: number): void {
  let leaving = false;
  const set = (value: boolean): void => {
    if (leaving === value) return;
    leaving = value;
    editor.updateOptions({ tabFocusMode: value });
  };

  editor.onKeyDown((event) => {
    if (Number(event.keyCode) === escape) set(true);
  });
  editor.onDidChangeModelContent(() => set(false));
  editor.onMouseDown(() => set(false));
  editor.onDidBlurEditorWidget(() => set(false));
}

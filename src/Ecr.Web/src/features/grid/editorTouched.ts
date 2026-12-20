/**
 * AN-39 / L8-15: whether a PERSON typed anything in the cell editor (D-283, Q10=A).
 *
 * ⛔ A click outside the editor (`applyOnClose`, T4-03) returns into `afteredit` what stood in the field -
 * and in an empty cell that is the shown `defaultValue`. This is not input: it must not be written.
 * But an EXPLICIT entry of a value equal to the default (`0` with default `0`) must be written, otherwise it is a
 * silent unsaved edit. Comparing with the default does not distinguish them - so the fact of
 * input is tracked: an `input`/`change` event in the editor.
 *
 * ⚠ List and date editors commit with their own action (choice, Enter/Tab, a day in the calendar) and
 * send an `ExplicitCommitEvent` (`announceExplicitCommit`); a click outside does not produce it - so for
 * a list "nothing chosen" does not write the default (Q10=A).
 *
 * ⚠ Live Chromium + real revo-grid 4.11: a click outside the editor WITHOUT `getValue` returns the cell value in
 * `beforeedit/afteredit` (not `undefined`) - so it is `untouched` that saves
 * us here from writing the shown default.
 */
export interface EditorTouched {
  isTouched(): boolean;
  reset(): void;
  dispose(): void;
}

const Wrapper = '.edit-input-wrapper';

/** Event that an editor with its own commit sends upward before `save()` (an explicit choice by the person). */
export const ExplicitCommitEvent = 'ecr:explicit-commit';

/** The editor tells the grid: an explicit commit is about to happen (not a click outside). */
export function announceExplicitCommit(editorElement: Element | null | undefined): void {
  editorElement?.dispatchEvent(new CustomEvent(ExplicitCommitEvent, { bubbles: true }));
}

export function trackEditorTouched(container: HTMLElement): EditorTouched {
  let touched = false;

  const inEditor = (target: EventTarget | null): target is Element =>
    target instanceof Element && target.closest(Wrapper) !== null;

  // An edit started by TYPING a character opens the editor already with that character (there is no `input`
  // event) - this is input, not merely entering the cell.
  let typedToOpen = false;

  const onKey = (event: Event): void => {
    const key = event as KeyboardEvent;
    if (inEditor(key.target)) return;

    typedToOpen = key.key.length === 1 && !key.ctrlKey && !key.metaKey && !key.altKey;
  };

  const onOpen = (event: Event): void => {
    if (!inEditor(event.target)) return;

    touched = typedToOpen;
    typedToOpen = false;
  };

  // List/date editors commit with an EXPLICIT action (choice, Enter, a day in the calendar) and report
  // it with an event; a click outside (`applyOnClose`) does not produce it.
  const onExplicitCommit = (): void => {
    touched = true;
  };

  const onInput = (event: Event): void => {
    if (inEditor(event.target)) touched = true;
  };

  container.addEventListener('keydown', onKey, true);
  container.addEventListener(ExplicitCommitEvent, onExplicitCommit);
  container.addEventListener('focusin', onOpen);
  container.addEventListener('input', onInput);
  container.addEventListener('change', onInput);

  return {
    isTouched: () => touched,
    reset: () => {
      touched = false;
    },
    dispose: () => {
      container.removeEventListener('keydown', onKey, true);
      container.removeEventListener(ExplicitCommitEvent, onExplicitCommit);
      container.removeEventListener('focusin', onOpen);
      container.removeEventListener('input', onInput);
      container.removeEventListener('change', onInput);
    },
  };
}

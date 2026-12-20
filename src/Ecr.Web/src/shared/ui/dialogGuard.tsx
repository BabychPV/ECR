import { useCallback, useEffect, useState, type JSX, type KeyboardEvent, type MouseEvent } from 'react';
import type { DiscardPrompt as DiscardPromptType } from './DiscardPrompt';

/**
 * «Discard changes?» for a dialog with UNSAVED input (G1, tester 06.12: «Esc/backdrop silently loses what was typed»).
 *
 * Implicit closing - `Esc`, backdrop click, the close icon - asks if there is input, and closes immediately if there is none (the question on
 * an empty dialog trains people to answer «yes» without reading; the same argument as in `Wizard.onExitUnsaved`). An explicit
 * «Cancel» in the dialog footer calls the owner's `onClose` directly and does not ask: the person themselves said «cancel».
 *
 * «Input» is either the owner's `dirty` (knows exactly) or any `input`/`change` event in the dialog fields after
 * opening (works without touching the form; text restored to the initial value is still considered input - the question
 * is an extra click, not data loss).
 *
 * ⚠ The question is a row inside the dialog itself, not a second `Modal` on top: a second modal would share the focus trap and
 * `Esc` with the first. Focus goes to «Keep editing» (the safe action, like `L6` in `ConfirmModal`), a repeated `Esc` or a click on the
 * backdrop dismisses the question and keeps the input.
 */
export interface DialogGuardOptions {
  readonly opened: boolean;
  readonly onClose: () => void;

  /** `false` - a dialog without data (confirmation, viewing): closes without questions. */
  readonly guard: boolean;

  /** The owner's exact flag; without it - «there was input in the fields after opening». */
  readonly dirty?: boolean | undefined;
}

export interface DialogGuard {
  /** Instead of the owner's `onClose` for `Modal`: it is called by `Esc`, the backdrop and the close icon. */
  readonly requestClose: () => void;

  /** On the dialog content wrapper: catches input in the fields. */
  readonly onInputCapture: () => void;
  readonly onChangeCapture: () => void;

  /**
   * Picking a list item (Mantine `Select`/`MultiSelect`/`Combobox`): it gives no `input`/`change` events, and the dropdown
   * list is in a portal, so it is caught through the React tree (portal events bubble to the owner). A click on `role=option`
   * or `Enter` in an open list field - is also «input».
   */
  readonly onClickCapture: (event: MouseEvent<HTMLElement>) => void;
  readonly onKeyDownCapture: (event: KeyboardEvent<HTMLElement>) => void;

  /** The question row (or `null`) - at the end of the dialog body. */
  readonly prompt: JSX.Element | null;
}

/** The question row module - one per app, loaded at the first opening of a guarded dialog. */
let promptModule: Promise<typeof DiscardPromptType> | null = null;

function loadPrompt(): Promise<typeof DiscardPromptType> {
  promptModule ??= import('./DiscardPrompt').then((module) => module.DiscardPrompt);

  return promptModule;
}

export function useDialogGuard({ opened, onClose, guard, dirty }: DialogGuardOptions): DialogGuard {
  const [typed, setTyped] = useState(false);
  const [asking, setAsking] = useState(false);
  const [Prompt, setPrompt] = useState<typeof DiscardPromptType | null>(null);

  // ⚠ The question row is loaded as soon as a guarded dialog opens (not with the route - budget D-132): it is already here before the first Esc.
  useEffect(() => {
    if (!opened || !guard || Prompt !== null) return undefined;
    let live = true;
    void loadPrompt().then((component) => {
      if (live) setPrompt(() => component);
    });

    return () => {
      live = false;
    };
  }, [Prompt, guard, opened]);

  // ⚠ Reset on EVERY open: input from the previous time does not make the new dialog «dirty».
  useEffect(() => {
    if (!opened) return;
    setTyped(false);
    setAsking(false);
  }, [opened]);

  const isDirty = guard && (dirty ?? typed);

  const requestClose = useCallback((): void => {
    if (asking) {
      setAsking(false);

      return;
    }
    if (isDirty) setAsking(true);
    else onClose();
  }, [asking, isDirty, onClose]);

  const markTyped = useCallback((): void => {
    if (guard && dirty === undefined) setTyped(true);
  }, [dirty, guard]);

  const discard = useCallback((): void => {
    setAsking(false);
    onClose();
  }, [onClose]);

  const prompt =
    asking && opened && Prompt !== null ? <Prompt onKeep={() => setAsking(false)} onDiscard={discard} /> : null;

  const onClickCapture = useCallback(
    (event: MouseEvent<HTMLElement>): void => {
      if ((event.target as HTMLElement).closest?.('[role="option"]')) markTyped();
    },
    [markTyped],
  );

  const onKeyDownCapture = useCallback(
    (event: KeyboardEvent<HTMLElement>): void => {
      const target = event.target as HTMLElement;
      if (event.key === 'Enter' && target.getAttribute('role') === 'combobox' && target.getAttribute('aria-expanded') === 'true') {
        markTyped();
      }
    },
    [markTyped],
  );

  return { requestClose, onInputCapture: markTyped, onChangeCapture: markTyped, onClickCapture, onKeyDownCapture, prompt };
}

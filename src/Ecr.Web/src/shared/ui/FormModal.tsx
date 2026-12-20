import { useCallback, type JSX, type ReactElement, type ReactNode } from 'react';
import { Group, Modal, type GroupProps, type ModalProps } from '@mantine/core';
import { EcrApiError } from '@/api/client';
import { submitOnEnter } from './dialogEnter';
import { useDialogGuard } from './dialogGuard';

export { submitOnEnter, useDialogGuard };
import { Hint } from './Hint';
import { problemText } from './problemText';
import './FormModal.css';

/**
 * Form dialog shell (G1, AC-1/AC-3 of card `integ-fx-ui-dialogs-fields`). The same props as `Modal`, so
 * replacing it is one import; adds:
 * - `Enter` in a field = the primary action (`dialogEnter.ts`; textarea - `Ctrl+Enter`);
 * - `Esc`, backdrop, close icon with UNSAVED input → «Discard changes?» (`dialogGuard.tsx`);
 * - a height that does not shrink while the dialog is open: a vanished hint banner does not pull the footer up from under the cursor
 *   (B-02, «Save slides out from under the cursor»);
 * - a sticky `DialogFooter`: buttons are visible at 1366×768 even when the form is longer than the screen (B-04, B-05).
 *
 * ⚠ Height only grows and only while open: a dialog that grew (an error appeared) does not jump back when it
 * disappears; the next opening measures anew. The limit is the screen height (Mantine's `--modal-y-offset`), beyond that the body scrolls.
 */
export type FormModalProps = ModalProps & {
  /** The exact unsaved flag; without it - «there was input in the fields after opening». */
  readonly dirty?: boolean | undefined;

  /** `false` - without the «Discard changes?» question (a dialog without own data or with its own question, like `Wizard`). */
  readonly guard?: boolean | undefined;

  /**
   * ✎ fx-dialogs-lows (AC-2): a change of the value resets «height only grows» - the dialog may shrink when the wizard moved
   * to a shorter step. Without the prop the height, as before, does not shrink while the dialog is open.
   */
  readonly resetKey?: string | number | undefined;
};

function joined(own: string, theirs: unknown): string {
  return typeof theirs === 'string' && theirs.length > 0 ? `${own} ${theirs}` : own;
}

export function FormModal({ dirty, guard = true, resetKey, onClose, opened, children, classNames, ...rest }: FormModalProps): JSX.Element {
  const shell = useDialogGuard({ opened, onClose, guard, dirty });
  const given = (typeof classNames === 'object' && classNames !== null ? classNames : {}) as Record<string, unknown>;

  /*
   * ⛔ A callback `ref`, not an effect on `opened`: the `Modal` content mounts on the next frame of the transition, so an effect on
   * opening would not yet see the node. Cleanup (React 19) removes the observer and the min-height.
   */
  const ratchet = useCallback((node: HTMLDivElement | null) => {
    if (node === null) return undefined;
    const content = node.closest<HTMLElement>('.ecr-dlg-content');
    if (content === null || typeof ResizeObserver === 'undefined') return undefined;

    let highest = 0;
    const observer = new ResizeObserver(() => {
      // ⚠ `offsetHeight`, not `getBoundingClientRect`: the opening transition scales the window (`pop`).
      const height = content.offsetHeight;
      if (height <= highest) return;
      highest = height;
      content.style.minHeight = `min(${String(height)}px, calc(100dvh - var(--modal-y-offset, 5dvh) * 2))`;
    });
    observer.observe(node);

    return () => {
      observer.disconnect();
      content.style.minHeight = '';
    };
  }, [resetKey]);

  return (
    <Modal
      onKeyDown={submitOnEnter}
      {...rest}
      opened={opened}
      onClose={shell.requestClose}
      classNames={{
        ...given,
        content: joined('ecr-dlg-content', given['content']),
        body: joined('ecr-dlg-body', given['body']),
      }}
    >
      <div
        ref={ratchet}
        className="ecr-dlg-fill"
        onInputCapture={shell.onInputCapture}
        onChangeCapture={shell.onChangeCapture}
        onClickCapture={shell.onClickCapture}
        onKeyDownCapture={shell.onKeyDownCapture}
        data-dialog-shell
      >
        {children}
      </div>
      {shell.prompt}
    </Modal>
  );
}

/**
 * The dialog button row: on the right, the primary one last. In `FormModal` (and `ResizableModal`) - sticky at the bottom of the visible
 * area and pushed to the bottom of the window; outside a dialog - an ordinary `Group`.
 */
export type DialogFooterProps = GroupProps & { readonly children: ReactNode };

export function DialogFooter({ children, ...rest }: DialogFooterProps): JSX.Element {
  return (
    <Group justify="flex-end" gap="xs" {...rest} className={joined('ecr-dlg-footer', rest.className)} data-dialog-footer>
      {children}
    </Group>
  );
}

// ⚠ `DisabledReason` and `fieldProblem` live here, not as separate modules: every separate chunk is one more name in the entry point's
// dependency map, and routes are at the edge of the D-132 budget (`DocumentPage` - within hundreds of bytes).

/**
 * A server refusal shown NEXT TO A FORM FIELD, not as a toast (AC-2 of card `integ-fx-ui-dialogs-fields`; tester
 * 06.12: «errors only as a toast after Save, the toast covers the label» - B-03, C-03, C-05).
 *
 * ⚠ Only refusals about INPUT (`400`, `409`, `422`): «no permission», a network failure or `500` do not belong to a field and
 * stay as a toast (`showApiError`). `field` is the `field` response extension (how the server names the faulty field:
 * `DataSourceHandlers`, `GasCompositionService`…), `null` - the server did not name a field; the form then puts the text under the
 * main field.
 */
export interface FieldProblem {
  readonly field: string | null;
  readonly message: string;

  /** Stable refusal code (`ECR-PWD-0422`…): the form uses it to decide which field to put it under when the server did not name one. */
  readonly code: string;

  /** Refusal catalog key (`err.ECR-USR-0422.emailInvalid`…) - a more precise field address than the code; `null` - none. */
  readonly messageKey: string | null;
}

export function fieldProblem(error: unknown): FieldProblem | null {
  if (!(error instanceof EcrApiError)) return null;
  const { status } = error.problem;
  if (status !== 400 && status !== 409 && status !== 422) return null;

  const shown = problemText(error);
  const field = error.problem.extensions2?.['field'];
  const key = error.problem.extensions2?.['messageKey'];

  return {
    field: typeof field === 'string' && field.length > 0 ? field : null,
    message: shown.detail ?? shown.title,
    code: error.problem.errorCode,
    messageKey: typeof key === 'string' && key.length > 0 ? key : null,
  };
}

/**
 * A disabled button with a «why» explanation (AC-2 of card `integ-fx-ui-dialogs-fields`; A-18 «Next disabled without
 * a hint», A-26 «Reject disabled with an empty reason without a hint»; `08-ux.md`: «disabled - with an explanation of why»).
 *
 * ⚠ A disabled button gets neither hover nor focus, so the hint is carried by the wrapper: it is in the `Tab` order while
 * the button is disabled, and disappears as soon as the reason is removed (`reason = null`) - an enabled button has no «why not» hint.
 */
export function DisabledReason({
  reason,
  children,
}: {
  /** Why the button is disabled (already translated) or `null` - the button is available. */
  readonly reason: string | null;
  readonly children: ReactElement;
}): JSX.Element {
  const active = reason !== null && reason.length > 0;

  // ⛔ The markup is ONE in both states: a conditional wrapper would remount the button on every toggle (focus and
  // node references would be lost - the B145 probe `closedDialogConfirm.test.tsx` holds exactly the button node).
  return (
    <Hint label={active ? reason : ''} focusable={active} disabled={!active}>
      <span className="ecr-disabled-reason" data-disabled-reason={active ? '' : undefined}>
        {children}
      </span>
    </Hint>
  );
}

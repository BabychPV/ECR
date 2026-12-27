import { createElement, type ComponentType, type ReactNode } from 'react';
import { Button, Group, Text, type ButtonProps, type GroupProps, type TextProps } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { isTransportErrorCode } from '@/api/client';
import { closeNotificationButtonProps, undoLabel as catalogUndoLabel } from './a11yLabels';
import { logSuppressedDetail, problemText } from './problemText';

/*
 * ⚠ Aliases, not direct `createElement(Button, …)` calls.
 *
 * Mantine components are POLYMORPHIC: their type is an intersection of generic signatures
 * (`component=` changes the set of allowed props), and under
 * `exactOptionalPropertyTypes` it does not narrow to `FunctionComponent<P>`,
 * which `createElement` expects (`TS2769`). JSX does not show this — it uses a
 * different type inference path, which is why the other files do not have the problem.
 *
 * ⚠ Narrowing does NOT weaken the check: the props listed here are still checked
 * as usual — an extra or wrong prop still will not compile. Exactly one thing is lost
 * — the ability to pass `component=` here, which is not needed here anyway.
 */
const UndoRow = Group as ComponentType<GroupProps & { children?: ReactNode }>;
const UndoText = Text as ComponentType<TextProps & { children?: ReactNode }>;
const UndoButton = Button as ComponentType<
  ButtonProps & { onClick: () => void; children?: ReactNode }
>;

/**
 * Accessible name of the close cross on a notification (UI pass, F8).
 *
 * ⛔ Mantine 7 renders this button via `<CloseButton>` WITHOUT text and without
 * `aria-label` (`Notification.mjs`: `withCloseButton && <CloseButton iconSize
 * … {...closeButtonProps} />`), so a screen reader announces it simply as "button".
 * Unlike the `NumberInput` counter arrows (which Mantine itself marks
 * `aria-hidden`, i.e. removed from the accessibility tree), the toast cross is
 * REACHABLE — and it is the only action that can remove the notification from the screen.
 *
 * ✎ `X-26`: the label now comes from the catalog (`common.closeNotification`) with an English
 * fallback — see `a11yLabels.ts`. Previously a literal stood here: the key did not exist, and
 * a bare `t()` without a string would have shown the screen reader a marked key (`⟦…⟧`).
 *
 * ⚠ Exported on purpose: `notifications.show(...)` is also called outside this
 * module (`features/workflow/SheetActions.tsx`, `pages/DocumentPage.tsx`,
 * `features/export/ExportButton.tsx`, `features/security/UserAccessEditor.tsx`,
 * `features/mapping/CreateMappingModal.tsx`, `pages/admin/SourcesPage.tsx`,
 * `pages/admin/PeriodsPage.tsx`, `pages/admin/SnapshotsPage.tsx`,
 * `pages/admin/GrantsPanel.tsx`), and a second literal in each of them would
 * drift from this one unnoticed.
 */
export const notificationCloseButtonProps = closeNotificationButtonProps;

/**
 * Shows the failure reason as the server named it.
 *
 * ⛔ Exactly `error.message`, not "failed". Failures in this system are meaningful:
 * "period closed — open the period first" (`ECR-PRD-4223`), "approval
 * rejected: the route does not contain your role" (`ECR-ACCS-0403`), "comment on
 * rejection is required" (`ECR-DOC-0422`). Replacing them with "something went
 * wrong" throws away the only hint that leads to an action (`FR-14.24`).
 *
 * ⚠ The function exists because this same block was copied into every screen.
 * Copied — meaning that sooner or later one of them is left with `String(error)`
 * unparsed, and that is where the failure becomes silent.
 */
export function showApiError(error: unknown): void {
  /*
   * ✎ 2026-09-20, human decision: "remove Ukrainian — it must depend
   * on the selected language". Here stood `error.message` (`detail ?? title`) without
   * language handling, and server sentences were written in Ukrainian — which the product
   * does not have (`D-95`: en, ru, kz).
   *
   * ⚠ A toast, unlike `ErrorAlert`, has NO separate title: hiding
   * an untranslated detail here means leaving only the problem's name. So,
   * when the details cannot be shown, a CODE is added to the name — with it
   * a support request stays unambiguous, and without it the toast
   * would become a bare "Conflict" with no lead.
   */
  const shown = problemText(error);

  logSuppressedDetail(shown);

  // ⚠ `R-19`: a code composed by the transport (`HTTP-404`) is not added —
  // "Not found · HTTP-404" repeats the name with a protocol number. The server code
  // (`ECR-…`) stays: it is the lead for support.
  const code = shown.code === null || isTransportErrorCode(shown.code) ? null : shown.code;

  notifications.show({
    color: 'statusError',
    message: shown.detail ?? (code === null ? shown.title : `${shown.title} · ${code}`),
    closeButtonProps: notificationCloseButtonProps,
  });
}

/** Shows an already prepared failure text (localized by the caller) with the same error toast as `showApiError`. */
export function showErrorText(message: string): void {
  notifications.show({ color: 'statusError', message, closeButtonProps: notificationCloseButtonProps });
}

/**
 * Shows a warning (action not performed for a known reason, not a request error).
 *
 * @param stays The warning is about work that is lost: it stays until the person closes it (in a few seconds nobody may be looking at the page), and
 *   with this name there is one of it, however many times it happens: one that is open gets the new text.
 * @param onClose The person has closed a warning that stays.
 */
export function showWarning(message: string, stays?: string, onClose?: () => void): void {
  // `show` ignores a name that is on the screen, `update` one that is not: exactly one of the two does something.
  if (stays !== undefined) notifications.update({ id: stays, message });
  notifications.show({
    color: 'statusWarning',
    message,
    ...(stays === undefined ? {} : { id: stays, autoClose: false }),
    ...(onClose === undefined ? {} : { onClose }),
    closeButtonProps: notificationCloseButtonProps,
  });
}

/** Shows a confirmation of a successful action. */
export function showDone(message: string): void {
  notifications.show({
    color: 'statusSuccess',
    message,
    closeButtonProps: notificationCloseButtonProps,
  });
}

/**
 * How long the "undo" window lives (directive No. 15, §2, Layer 2: `ms = 8000`).
 *
 * ⚠ Eight seconds is not "to hang around longer": it is the time in which a person manages to
 * READ what exactly happened and only then decide. A toast for 3–4 seconds
 * with an "undo" button is a button that people touch by accident or
 * fail to touch at all.
 */
const UndoWindowMs = 8000;

/** Toast number: the id is needed to close OWN toast, not a neighboring one. */
let undoSequence = 0;

/**
 * Toast with an "undo" action (`L7`: after the action — what happened and what next).
 *
 * ⛔ **By default — compensation, not deferral.** `onUndo`
 * is called EXACTLY when the user pressed "undo"; the action itself at that
 * moment has already been performed by the caller. This was chosen because the deferred variant has a
 * cost paid by someone other than who chose it: the tab is closed, the laptop is
 * folded, the network drops — and an action the person was already told about in the past
 * tense ("Document submitted") never happens, and no trace is left
 * on the screen. Reporting a state that will not exist later is worse than making
 * an extra request and cancelling it.
 *
 * ⚠ But the deferred variant is **available**, and this is exactly what the directive requires
 * ("executed AFTER the timer expires or immediately with compensation — decided
 * on the screen"): the function returns `Promise<boolean>` — `true` if "undo"
 * was pressed, `false` if the window expired or the toast was closed with the cross. A screen where the
 * server CANNOT "undo" waits for `false` and only then makes the request:
 *
 *     if (!(await showUndo(msg, () => {}))) await api.delete(id);   // deferred
 *     await api.delete(id); void showUndo(msg, () => api.restore(id)); // compensation
 *
 * ⛔ The timer here is OWN, not Mantine's `autoClose`, although `autoClose` is
 * also set to the same number. `autoClose` decides when the toast disappears from the screen;
 * the `Promise` — when the decision window is CLOSED, and that is a promise to the caller,
 * and it must not depend on whether `<Notifications />` is mounted and whether
 * the exit animation finished.
 *
 * ⚠ The promise settles exactly once (`settled`): a pressed button first
 * resolves the `Promise` and only then hides the toast — otherwise `onClose` from
 * its own `hide` would be read as "window expired".
 *
 * ✎ `X-26`: `undoLabel` defaults to the catalog (`common.undo`) with an
 * English fallback (`a11yLabels.ts`), not a literal. A caller with its
 * own label still passes it itself.
 */
export function showUndo(
  message: string,
  onUndo: () => void,
  ms: number = UndoWindowMs,
  undoLabel = catalogUndoLabel(),
): Promise<boolean> {
  undoSequence += 1;

  const id = `ecr-undo-${String(undoSequence)}`;

  return new Promise<boolean>((resolve) => {
    let settled = false;
    let timer: ReturnType<typeof setTimeout> | undefined;

    function settle(undone: boolean): void {
      if (settled) return;

      settled = true;

      if (timer !== undefined) clearTimeout(timer);
      if (undone) onUndo();

      resolve(undone);
    }

    timer = setTimeout(() => {
      settle(false);
      notifications.hide(id);
    }, ms);

    notifications.show({
      id,
      autoClose: ms,
      closeButtonProps: notificationCloseButtonProps,

      // The cross is also a "no" answer: the window is closed, the action is not cancelled.
      onClose: () => {
        settle(false);
      },

      /*
       * ⚠ `createElement`, not JSX: the file stays `.ts`. Renaming to
       * `.tsx` for two nodes would touch imports in thirteen places and
       * come as a separate rename PR (CLAUDE.md §4) — the cost is higher than the
       * inconvenience of two calls.
       *
       * ⚠ Exactly `Button`, not text with `onClick`: "undo" must be reachable
       * by Tab and trigger with Space (`FR-14.19`), and a screen reader must hear a
       * role that promises an action.
       */
      message: createElement(
        UndoRow,
        { gap: 'xs', wrap: 'nowrap', justify: 'space-between' },
        createElement(UndoText, { size: 'sm' }, message),
        createElement(
          UndoButton,
          {
            size: 'xs',
            variant: 'default',
            onClick: () => {
              settle(true);
              notifications.hide(id);
            },
          },
          undoLabel,
        ),
      ),
    });
  });
}

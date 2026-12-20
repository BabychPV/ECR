import { useEffect, useState, type JSX, type ReactNode } from 'react';
import { Button, Textarea } from '@mantine/core';
import { hasText, t } from '@/shared/i18n';
import { DialogFooter, DisabledReason, FormModal } from './FormModal';
import { useRestoreFocus } from './useRestoreFocus';

/**
 * A dialog that collects a **mandatory reason** for an action.
 *
 * ⛔ The reason is not needed for the log. A rejection without explanation returns
 * the work to someone who does not know what to fix (`FR-5.15`); returning a period without a
 * reason will not explain in a year why the numbers for a closed month changed
 * (`D-67`). The domain requires it itself and refuses with `ECR-DOC-0422` — but learning
 * about a mandatory field from a server refusal means pressing a button, waiting and
 * reading red text where it was enough to ask up front.
 *
 * ⚠ The confirm button is **disabled** while the field is empty: an enabled button
 * that is guaranteed to yield 422 is the same promise the system does not keep.
 *
 * ⚠ `minLength` (directive No. 15, §2, Layer 2) — the same idea carried through to the
 * domain: a «.» of one character is formally non-empty and explains just as little
 * to whoever reads it a year later. The threshold is set by the CALLER, because it
 * depends on the action: rejecting a sheet and returning a closed period cost
 * different amounts.
 */
export function ReasonModal({
  opened,
  title,
  label,
  description,
  confirmLabel,
  isPending,
  minLength,
  maxLength,
  returnFocusTo,
  children,
  onConfirm,
  onClose,
}: {
  opened: boolean;
  title: string;
  label: string;
  description?: string | undefined;
  confirmLabel: string;
  isPending?: boolean | undefined;

  /**
   * How many significant characters are needed for the button to become enabled.
   *
   * ⚠ Without it the threshold is ONE character, i.e. literally the current behavior
   * («field is not empty»), not zero: zero would mean an enabled button over an
   * empty field, which is the `422` the dialog exists to prevent.
   */
  minLength?: number | undefined;

  /**
   * How many characters the field accepts at most (by default - no limit).
   *
   * ⚠ The limit is hard in the field itself, not red text after typing: the server
   * would refuse with `422` (`reasonTooLong`), and reading that from a refusal is the same
   * defect the dialog exists against. Counted before `trim()`, so
   * what is sent (after `trim()`) will not exceed the limit.
   */
  maxLength?: number | undefined;

  /**
   * Where to return focus if the element that opened the dialog has already disappeared (a menu item disappears along with the dropdown):
   * usually the menu button itself. Without it - the menu button via `aria-labelledby`, then the page heading.
   */
  returnFocusTo?: (() => HTMLElement | null) | undefined;

  /** Information above the reason field worth seeing before confirming (e.g. consequences of the action). They do not block confirmation. */
  children?: ReactNode;
  onConfirm: (reason: string) => void;
  onClose: () => void;
}): JSX.Element {
  const [reason, setReason] = useState('');
  useRestoreFocus(opened, returnFocusTo);

  // ⛔ Characters are counted AFTER `trim()` — the same ones that go to the server
  // (`onConfirm(reason.trim())` below). Otherwise the threshold could be bypassed with spaces:
  // ten presses of the space bar would enable the button, and the domain would receive an
  // empty string and refuse with `ECR-DOC-0422` — exactly what the dialog
  // was meant to prevent.
  const required = Math.max(1, minLength ?? 1);
  const enough = reason.trim().length >= required;

  // ⚠ The field is cleared on EVERY open, not on close. The reason
  // of the previous action left in the field is the quietest way to sign
  // a rejection with an explanation from an entirely different sheet.
  useEffect(() => {
    if (opened) setReason('');
  }, [opened]);

  return (
    // ⛔ `returnFocus={false}`: focus is returned by `useRestoreFocus`. Mantine's own `returnFocus` would later focus
    // the remembered menu item, which unmounts a moment later, and would steal focus from the menu button (race P3-F2).
    // ✎ G1: a typed reason is unsaved: `Esc`/backdrop ask «Discard changes?»; `Ctrl+Enter` in the field — confirm.
    <FormModal opened={opened} onClose={onClose} title={title} returnFocus={false} dirty={reason.trim().length > 0}>
      {children}
      <Textarea
        label={label}
        description={description}
        value={reason}
        onChange={(event) => setReason(event.currentTarget.value)}
        maxLength={maxLength}
        minRows={3}
        autosize
        data-autofocus
      />

      <DialogFooter mt="md">
        <Button variant="default" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        {/* ✎ A-26 (tester 06.12): the disabled button explains WHY (the reason is missing) instead of staying silent. */}
        <DisabledReason reason={enough ? null : reasonNeeded(required)}>
          <Button
            disabled={!enough}
            data-dialog-primary
            loading={isPending === true}
            /*
             * ⛔ B145: a closed dialog does not confirm. After `opened = false` the `Modal` stays ~200 ms
             * in the DOM (closing animation) with the typed reason in the field, while the owner has already finished the action and
             * cleared the busy state — a click on the button of the closing dialog ran the action a SECOND time with the same reason.
             */
            onClick={() => {
              if (opened) onConfirm(reason.trim());
            }}
          >
            {confirmLabel}
          </Button>
        </DisabledReason>
      </DialogFooter>
    </FormModal>
  );
}

/** Why confirmation is still disabled: the reason is missing (with the threshold, if it is larger than one character). */
function reasonNeeded(required: number): string {
  if (required <= 1) return hasText('dialog.reasonRequired') ? t('dialog.reasonRequired') : 'Enter a reason first.';

  return hasText('dialog.reasonMinLength')
    ? t('dialog.reasonMinLength', { min: required })
    : `Enter a reason of at least ${String(required)} characters.`;
}

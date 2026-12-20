import { useEffect, useState, type JSX, type ReactNode } from 'react';
import { Button, Group, List, Modal, Stack, Text, TextInput } from '@mantine/core';
import { t } from '@/shared/i18n';
import { useRestoreFocus } from './useRestoreFocus';

/**
 * Confirmation of an IRREVERSIBLE action (`KIT.md` §6.9 `ConfirmDialog`, rule `L6`).
 *
 * ⛔ Rule `L6` verbatim: «object name in the heading, verb on the button,
 * **focus on Cancel**; test: `document.activeElement` = Cancel».
 *
 * ⚠ Focus on the SAFE action is not a matter of taste. A dialog in which `Enter`
 * immediately performs the irreversible is worse than no dialog: it creates
 * a feeling of protection that does not exist. A person used to confirming
 * with «Enter» will delete a role, close a period and publish a version without ever
 * reading WHAT exactly they are confirming.
 *
 * ⛔ Today confirmations are assembled by hand on pages
 * (`PeriodsPage.tsx` - archiving, `MethodologyVersionsPage.tsx` - formula
 * deletion): `<Modal>` + `<Text>` + `<Group>` with two buttons, WITHOUT
 * `data-autofocus`. In such a form the Mantine focus trap takes the first
 * focusable node in the DOM - which is the close icon in the dialog header, not «Cancel».
 * That is, the protection that rule `L6` describes is simply not implemented there, and
 * no test caught it. This is the form the component replaces.
 */
interface ConfirmConsequence {
  readonly text: string;

  /**
   * ⚠ «Note» is not a consequence but a clarification (dimmed). Consequences and notes
   * are separated deliberately: a list where everything is equally bold is read diagonally.
   */
  readonly note?: boolean | undefined;
}

interface TypeToConfirm {
  /** The string that must be typed verbatim (usually the object name). */
  readonly value: string;

  /**
   * ⛔ The field label is REQUIRED, and that is why this is an object, not a separate string prop:
   * a field without `label` violates `FR-14.20`, which stops the linter. A placeholder
   * does not count: it disappears at the first character.
   */
  readonly label: string;
}

interface ConfirmModalProps {
  readonly opened: boolean;

  /** ⚠ With the OBJECT NAME: «Delete role “Night shift”?», not «Are you sure?». */
  readonly title: string;

  readonly text?: ReactNode | undefined;
  readonly consequences?: readonly (string | ConfirmConsequence)[] | undefined;

  /** ⚠ A VERB on the confirm button: «Delete role», not «OK». */
  readonly verb: string;

  /** ⚠ Default is the existing catalog key `common.cancel`. */
  readonly cancelLabel?: string | undefined;

  /** ⚠ Default `true`: this dialog exists precisely for the irreversible. */
  readonly danger?: boolean | undefined;

  readonly typeToConfirm?: TypeToConfirm | undefined;

  /**
   * An external reason why confirming makes NO SENSE.
   *
   * ⚠ The prop exists because it is already done this way in place: `PeriodsPage.tsx`
   * blocks archiving while there are open periods - the server will refuse anyway
   * with `409 ECR-PRD-0409`, and a confirmation doomed to refusal in advance is
   * worse than an unavailable button. Without this prop the component would not have replaced the
   * existing dialog, but become a second one alongside.
   */
  readonly confirmDisabled?: boolean | undefined;

  readonly isPending?: boolean | undefined;

  /** Where to return focus if the element that opened the dialog (a menu item) is already gone; see `useRestoreFocus`. */
  readonly returnFocusTo?: (() => HTMLElement | null) | undefined;
  readonly onConfirm: () => void;
  readonly onClose: () => void;

  /**
   * An arbitrary BLOCK between the consequences and the buttons - something that is not a sentence.
   *
   * ⚠ Added for X-23 (fourth UX round): the delete dialog for a unit and a
   * reference entry shows the «where used» check state - a skeleton, a list of
   * dependents with kind badges, a refusal. `text` is unsuitable for this: it
   * goes into `<Text>` (i.e. `<p>`), and a block inside a paragraph is invalid
   * markup (R-20). Existing calls pass nothing and do not change.
   */
  readonly children?: ReactNode | undefined;
}

function asConsequence(item: string | ConfirmConsequence): ConfirmConsequence {
  return typeof item === 'string' ? { text: item } : item;
}

export function ConfirmModal({
  opened,
  title,
  text,
  consequences,
  verb,
  cancelLabel,
  danger = true,
  typeToConfirm,
  confirmDisabled,
  isPending,
  returnFocusTo,
  onConfirm,
  onClose,
  children,
}: ConfirmModalProps): JSX.Element {
  const [typed, setTyped] = useState('');
  useRestoreFocus(opened, returnFocusTo);

  /*
   * ⚠ The field is cleared on EVERY open - the same argument as in
   * `ReasonModal`: an object name typed for the PREVIOUS deletion makes
   * the next deletion's button active before the person has read the
   * heading.
   */
  useEffect(() => {
    if (opened) setTyped('');
  }, [opened]);

  const cancel = cancelLabel ?? t('common.cancel');
  const items = consequences ?? [];
  const hasText = text !== undefined && text !== null && text !== '' && text !== false;

  // The comparison is VERBATIM (up to the string edges): that is the whole point of the field -
  // to make the person read the name, not press «yes».
  const typeBlocked = typeToConfirm !== undefined && typed.trim() !== typeToConfirm.value;

  return (
    <Modal
      opened={opened}
      onClose={onClose}
      title={title}
      // ⛔ Focus is returned by `useRestoreFocus` (Mantine's own `returnFocus` would steal it from the menu button, race P3-F2).
      returnFocus={false}
      /*
       * ⚠ The close icon DELIBERATELY keeps Mantine's own name («Close») and does not
       * get the label «Cancel». Two buttons with the same name in the same
       * dialog are announced identically by the screen reader, and the element list
       * stops distinguishing them. Here, unlike `DetailDrawer`, the close icon
       * is not the only way out: next to it is a named cancel button, which
       * holds the focus.
       */
    >
      <Stack gap="sm">
        {hasText ? <Text size="sm">{text}</Text> : null}

        {/*
         * ⛔ `D15-06`: an empty `consequences[]` does NOT produce an empty list.
         * A `<List>` without items is an indent and a marker of emptiness where
         * the reader expects content.
         */}
        {items.length > 0 ? (
          <List
            size="sm"
            spacing="xs"
            data-testid="confirm-consequences"
            /*
             * ✎ DOCUX (UI review 27.11, «Delete document…»): the Mantine marker sits INSIDE the line (`list-style-position: inside`),
             * and the item wrapper (`inline-flex`) takes the full width - a long item overflowed the dialog by the marker width, and
             * the dialog got a horizontal scrollbar. The marker is in the left padding, the text wraps.
             */
            styles={{ root: { listStylePosition: 'outside', paddingInlineStart: 'var(--mantine-spacing-md)' } }}
          >
            {items.map((item) => {
              const consequence = asConsequence(item);

              return (
                <List.Item key={consequence.text}>
                  <Text size="sm" {...(consequence.note === true ? { c: 'dimmed' } : {})}>
                    {consequence.text}
                  </Text>
                </List.Item>
              );
            })}
          </List>
        ) : null}

        {children !== undefined && children !== null ? <div data-testid="confirm-body">{children}</div> : null}

        {typeToConfirm !== undefined ? (
          <TextInput
            label={typeToConfirm.label}
            value={typed}
            onChange={(event) => setTyped(event.currentTarget.value)}
            data-testid="confirm-type-to-confirm"
          />
        ) : null}

        <Group justify="flex-end" gap="xs">
          {/*
           * ⛔ `data-autofocus` stands here and ONLY here. The Mantine focus trap
           * (`@mantine/hooks/use-focus-trap`) looks for `[data-autofocus]` first;
           * if it finds none, it takes the first focusable node, i.e. the close icon in
           * the header. Moving the attribute to the confirm button = making
           * `Enter` the executor of the irreversible action.
           */}
          <Button variant="default" data-autofocus onClick={onClose} data-testid="confirm-cancel">
            {cancel}
          </Button>

          <Button
            {...(danger ? { color: 'statusError' } : {})}
            loading={isPending === true}
            disabled={typeBlocked || confirmDisabled === true}
            /*
             * ⛔ B145: a closed dialog does not confirm. After `opened = false` the `Modal` stays ~200 ms
             * in the DOM (closing animation), while the owner has already finished the action at that moment and
             * cleared the busy flag - a click on the button of the closing dialog fired the action a SECOND time (a second DELETE/POST
             * without confirmation). The condition is here, not in the owners: the dialog itself knows whether it is open.
             */
            onClick={() => {
              if (opened) onConfirm();
            }}
            data-testid="confirm-verb"
          >
            {verb}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}

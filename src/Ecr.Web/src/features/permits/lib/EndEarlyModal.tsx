import { useEffect, useState, type JSX } from 'react';
import { Button, Group, Modal, Text, Textarea, VisuallyHidden } from '@mantine/core';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';

export interface EndEarlyModalProps {
  readonly opened: boolean;
  readonly title: string;
  readonly label: string;
  readonly description: string;
  readonly confirmLabel: string;
  readonly minLength: number;
  readonly isPending: boolean;
  /** Server refusal that the person fixes right here (the dialog does NOT close). `null` - no refusal. */
  readonly error: string | null;
  /** The person changed the reason: the old refusal lost its force. */
  readonly onEdit: () => void;
  readonly returnFocusTo: () => HTMLElement | null;
  readonly onConfirm: (reason: string) => void;
  readonly onClose: () => void;
}

/**
 * PUI-5: "End early" with an error INSIDE the dialog.
 *
 * `ReasonModal` (shared/ui) cannot show a refusal: it went as a toast or the dialog closed and the reason was lost.
 * Here the same behaviour (the `minLength` threshold after `trim()`, clearing on open, focus return), plus
 * `error` on the reason field - Mantine sets `aria-invalid` and links the text with the field.
 */
export function EndEarlyModal({
  opened,
  title,
  label,
  description,
  confirmLabel,
  minLength,
  isPending,
  error,
  onEdit,
  returnFocusTo,
  onConfirm,
  onClose,
}: EndEarlyModalProps): JSX.Element {
  const [reason, setReason] = useState('');
  const [note, setNote] = useState('');
  useRestoreFocus(opened, returnFocusTo);
  const confirmLoading = usePendingLoading(isPending);

  useEffect(() => {
    if (opened) {
      setReason('');
      setNote('');
    }
  }, [opened]);

  const required = Math.max(1, minLength);
  const enough = reason.trim().length >= required;

  return (
    <Modal opened={opened} onClose={onClose} title={title} returnFocus={false}>
      <Textarea
        label={label}
        description={
          <>
            {description}
            {/* KI-04: the person did not see the `minLength` threshold - the button just did not enable. The hint lies in the field DESCRIPTION (Mantine
                links it to the field via `aria-describedby`) and disappears as soon as the threshold is reached. */}
            {enough ? null : (
              <Text component="span" display="block" inherit data-testid="end-reason-hint">
                {t('permits.endEarly.minLengthHint', { min: String(required) })}
              </Text>
            )}
          </>
        }
        value={reason}
        onChange={(event) => {
          const value = event.currentTarget.value;
          setReason(value);
          // The region is silent until there is a TRANSITION: the initial hint text is already read from the field description (no double reading).
          const nextEnough = value.trim().length >= required;
          if (nextEnough !== enough) {
            setNote(nextEnough ? t('permits.endEarly.minLengthReached') : t('permits.endEarly.minLengthHint', { min: String(required) }));
          }
          if (error !== null) onEdit();
        }}
        error={error}
        minRows={3}
        autosize
        data-autofocus
      />
      {/* The hint in the field description is read on focus (`aria-describedby`), but the screen reader will not announce its DISAPPEARANCE. Hence a separate
          permanent live region: EMPTY until there was a transition, and then its text changes only on the "too few" ⇄
          "enough" transition (not on every letter), so the screen reader announces the transition once and does not duplicate the description. */}
      <VisuallyHidden role="status" aria-live="polite" aria-atomic data-testid="end-reason-status">
        {note}
      </VisuallyHidden>

      <Group justify="flex-end" mt="md">
        <Button variant="default" onClick={onClose}>
          {t('common.cancel')}
        </Button>
        {/* ⛔ B145b: a dialog that is closing (still ~200 ms in the DOM, the reason still in the field) does not confirm a second time -
            the same protection as in `shared/ui/ReasonModal`. */}
        <Button
          disabled={!enough}
          loading={confirmLoading}
          onClick={() => {
            if (opened) onConfirm(reason.trim());
          }}
        >
          {confirmLabel}
        </Button>
      </Group>
    </Modal>
  );
}

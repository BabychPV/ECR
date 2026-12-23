import type { JSX } from 'react';
import { Button, Group, Modal, Stack, Textarea, TextInput } from '@mantine/core';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { t } from '@/shared/i18n';
import { BusinessKeyMaxLength } from './documentActionsApi';

/** The form state is held by `useBusinessKeyChangeAction`; the dialog only draws it. */
export interface BusinessKeyChangeDialogProps {
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly newKey: string;
  readonly onNewKeyChange: (value: string) => void;
  readonly reason: string;
  readonly onReasonChange: (value: string) => void;
  /** `422 rekeyKeyInvalid` — under the key field. */
  readonly keyError: string | null;
  /** `422 rekeyReasonRequired` — under the reason field. */
  readonly reasonError: string | null;
  /** Other refusals — as a banner under the fields, the form stays. */
  readonly bannerError: unknown;
  readonly canSubmit: boolean;
  /** Mutation in flight (`useMutation().isPending`). */
  readonly isPending: boolean;
  readonly onConfirm: () => void;
}

/**
 * Dialog "Change case number" (FR-3.9) — as a separate chunk (`D-132`): changing the key is a rare action with a
 * dangerous right, and an auto-height `Textarea` plus the key field would be carried by the document page in the route
 * chunk for everyone who opened it. The logic (rights, mutation, refusal parsing) — in
 * `BusinessKeyChangeAction.tsx`.
 */
export function BusinessKeyChangeDialog({
  opened,
  onClose,
  newKey,
  onNewKeyChange,
  reason,
  onReasonChange,
  keyError,
  reasonError,
  bannerError,
  canSubmit,
  isPending,
  onConfirm,
}: BusinessKeyChangeDialogProps): JSX.Element {
  return (
    <Modal opened={opened} onClose={onClose} title={t('documents.changeKeyTitle')}>
      <Stack gap="sm">
        <TextInput
          label={t('documents.newBusinessKey')}
          description={t('documents.newBusinessKeyHint', { max: BusinessKeyMaxLength })}
          value={newKey}
          onChange={(event) => onNewKeyChange(event.currentTarget.value)}
          error={keyError}
          data-autofocus
        />

        <Textarea
          label={t('workflow.reason')}
          value={reason}
          onChange={(event) => onReasonChange(event.currentTarget.value)}
          error={reasonError}
          minRows={3}
          autosize
        />

        {bannerError !== null && <ErrorAlert error={bannerError} />}

        <Group justify="flex-end" mt="xs">
          <Button variant="default" onClick={onClose} data-testid="business-key-cancel">
            {t('common.cancel')}
          </Button>
          <Button
            disabled={!canSubmit}
            loading={isPending}
            onClick={() => {
              // ⛔ B149 (KIT §6.9): the owner keeps the dialog mounted, and `rekeyStale` closes it — the button of a closed
              // `Modal` (~200 ms in the DOM, fields in place) would send a second key-change request.
              if (!opened || isPending) return;
              onConfirm();
            }}
            data-testid="business-key-confirm"
          >
            {t('documents.changeKey')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}

import { useEffect, useState, type JSX } from 'react';
import { Button, Stack, Text, Textarea } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { formatPeriodKey } from '@/shared/format';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, DisabledReason, FormModal } from '@/shared/ui/FormModal';
import { showDone } from '@/shared/ui/notify';
import { reopenCalcSubjectPeriod, type CalcSubject } from './api';

/** Longest reason the server accepts (`err.ECR-REQ-0422.calcSubjectReopenReasonRequired`). */
const ReasonMaxLength = 400;

/**
 * ✎ project-window (stage 4, §7.6): the «Return month to work» dialog — an approved month of the stream becomes open again.
 * The reason is REQUIRED (goes to the journal). Server refusals (the month has no owner project, the project window is closed, the project is
 * archived) are shown by the dialog banner — only the server knows the conditions.
 */
export function ReopenPeriodDialog({
  subject,
  periodKey,
  onClose,
}: {
  readonly subject: CalcSubject;
  /** The month being returned; `null` — the dialog is closed. */
  readonly periodKey: number | null;
  readonly onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const opened = periodKey !== null;
  const [reason, setReason] = useState('');
  // The month name stays in the title while the dialog is closing.
  const [shownKey, setShownKey] = useState<number | null>(periodKey);

  const reopen = useMutation({
    // The dialog banner shows the refusal — the global toast does not duplicate it.
    meta: { handled: true },
    mutationFn: (target: { readonly periodKey: number; readonly reason: string }) =>
      reopenCalcSubjectPeriod(subject.id, target.periodKey, target.reason),
    onSuccess: async (period) => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.calcSubjects.subject(subject.id) });
      showDone(t('flaring.reopened', { period: formatPeriodKey(period.periodKey) }));
      onClose();
    },
  });
  const saving = usePendingLoading(reopen.isPending);

  // The reason and the previous refusal are clean on EVERY open.
  useEffect(() => {
    if (periodKey === null) return;
    setShownKey(periodKey);
    setReason('');
    reopen.reset();
    // Only opening resets the fields.
  }, [periodKey]);

  const reasonGiven = reason.trim().length > 0;
  const disabledReason = reasonGiven ? null : t('flaring.reopenReasonNeeded');

  return (
    <FormModal
      opened={opened}
      onClose={onClose}
      title={t('flaring.reopenTitle', { period: shownKey === null ? '' : formatPeriodKey(shownKey), name: subject.name })}
      dirty={reasonGiven}
    >
      <Stack gap="sm" data-testid="flaring-reopen-dialog">
        <Text size="sm">{t('flaring.reopenText')}</Text>
        <Textarea
          required
          label={t('flaring.reopenReason')}
          description={t('flaring.reopenReasonHint')}
          value={reason}
          onChange={(event) => setReason(event.currentTarget.value)}
          maxLength={ReasonMaxLength}
          minRows={2}
          autosize
          data-autofocus
        />

        {reopen.error !== null && <ErrorAlert error={reopen.error} />}

        <DialogFooter wrap="nowrap">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <DisabledReason reason={disabledReason}>
            <Button
              disabled={disabledReason !== null}
              loading={saving}
              data-dialog-primary
              onClick={() => {
                // ⛔ B149 (KIT §6.9): the button of a closed `Modal` (~200 ms in the DOM) returns nothing; and one request at a time.
                if (periodKey === null || reopen.isPending || disabledReason !== null) return;
                reopen.mutate({ periodKey, reason: reason.trim() });
              }}
            >
              {t('flaring.reopen')}
            </Button>
          </DisabledReason>
        </DialogFooter>
      </Stack>
    </FormModal>
  );
}

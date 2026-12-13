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

/** Найдовша причина, яку приймає сервер (`err.ECR-REQ-0422.calcSubjectReopenReasonRequired`). */
const ReasonMaxLength = 400;

/**
 * ✎ project-window (етап 4, §7.6): діалог «Повернути місяць у роботу» — погоджений місяць потоку знову стає відкритим.
 * Причина ОБОВ'ЯЗКОВА (йде в журнал). Відмови сервера (місяць не має проєкту-власника, вікно проєкту закрите, проєкт в
 * архіві) показує банер діалогу — умови знає лише сервер.
 */
export function ReopenPeriodDialog({
  subject,
  periodKey,
  onClose,
}: {
  readonly subject: CalcSubject;
  /** Місяць, який повертають; `null` — діалог закритий. */
  readonly periodKey: number | null;
  readonly onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const opened = periodKey !== null;
  const [reason, setReason] = useState('');
  // Назва місяця лишається в заголовку, поки діалог закривається.
  const [shownKey, setShownKey] = useState<number | null>(periodKey);

  const reopen = useMutation({
    // Відмову показує банер діалогу — глобальний тост її не дублює.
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

  // Причина й попередня відмова — чисті при КОЖНОМУ відкритті.
  useEffect(() => {
    if (periodKey === null) return;
    setShownKey(periodKey);
    setReason('');
    reopen.reset();
    // Лише відкриття скидає поля.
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
                // ⛔ B149 (KIT §6.9): кнопка закритого `Modal` (~200 мс у DOM) нічого не повертає; і один запит за раз.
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

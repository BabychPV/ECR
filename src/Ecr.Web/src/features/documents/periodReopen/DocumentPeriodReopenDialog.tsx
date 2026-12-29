import '@mantine/dates/styles.css';
import { useState, type JSX } from 'react';
import { Button, Group, Modal, Stack, Text, Textarea } from '@mantine/core';
import { DateTimePicker } from '@mantine/dates';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { calendarLocale } from '@/shared/dates/calendarLocale';
import { usePeriodName } from '@/features/documents/documentPeriod';
import { language, t } from '@/shared/i18n';
import { untilTextInZone } from '@/shared/siteMoment';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showDone } from '@/shared/ui/notify';
import { postDocumentPeriodReopen } from './api';

/** Maximum reason length — as `DocumentPeriodReopen.MaxReasonLength` on the server. */
export const ReopenReasonMaxLength = 400;

export interface DocumentPeriodReopenDialogProps {
  readonly documentId: number;
  readonly periodKey: number;
  /** Default deadline from the server — end of the site's day (UTC, ISO). */
  readonly defaultOpenUntil: string;
  /** Site zone (IANA) for the deadline in the toast; without it — the browser zone (✎ AN-178). */
  readonly timeZoneId?: string | null | undefined;
  readonly onClose: () => void;
}

/**
 * The "Reopen January 2026 for this document…" dialog (acceptance 08.11 (i1)): the reason is required, "Open until" — by
 * default the end of the site's day; the text states directly that only this document is opened, and the rest stays
 * closed.
 *
 * ⚠ A separate chunk (`D-132`) together with `@mantine/dates` and its styles — the document page does not carry them.
 * ⚠ Time — in the browser zone (the field shows and sends a moment; the server stores UTC).
 */
export function DocumentPeriodReopenDialog({
  documentId,
  periodKey,
  defaultOpenUntil,
  timeZoneId,
  onClose,
}: DocumentPeriodReopenDialogProps): JSX.Element {
  const queryClient = useQueryClient();
  const [reason, setReason] = useState('');
  const [until, setUntil] = useState<Date | null>(() => new Date(defaultOpenUntil));
  const period = usePeriodName()(periodKey);

  const mutation = useMutation({
    // The dialog shows the refusal itself (ErrorAlert), so the global toast must stay silent.
    meta: { handled: true },
    mutationFn: () =>
      postDocumentPeriodReopen(documentId, {
        periodKey,
        reason: reason.trim(),
        openUntil: until === null ? null : until.toISOString(),
      }),
    onSuccess: async (view) => {
      // Exception state, the document (its keys are under the same prefix) and slices: the grid becomes editable.
      // ✎ debt-1109 i4-P3: and the Periods tab (the calendar and the exceptions list `projectDocumentReopensKey` — both under the
      // prefix `['periods']`): without this, returning to Periods showed the month as plain "Locked" until reload.
      // The dialog does not know the document's project, so the prefix without it — only mounted calendars are re-read.
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: queryKeys.document.ofDocument(documentId) }),
        queryClient.invalidateQueries({ queryKey: queryKeys.slices.all() }),
        queryClient.invalidateQueries({ queryKey: ['periods'] }),
      ]);
      // ✎ AN-178: the deadline — in the site zone with the end-of-day rule (`untilTextInZone`), like the banner and the month strip;
      // before that — `formatDateTime` in the browser zone: the same deadline in the toast and the banner read differently.
      showDone(t('document.reopen.done', { period, until: untilTextInZone(view.openUntil, timeZoneId) }));
      onClose();
    },
  });
  const loading = usePendingLoading(mutation.isPending);

  const reasonMissing = reason.trim().length === 0;
  const untilInvalid = until === null || until.getTime() <= Date.now();

  return (
    <Modal opened onClose={onClose} title={t('document.reopen.dialogTitle', { period })}>
      <Stack gap="sm">
        <Text size="sm" data-testid="document-period-reopen-scope">
          {t('document.reopen.dialogScope', { period })}
        </Text>

        <Textarea
          label={t('document.reopen.reason')}
          required
          value={reason}
          onChange={(event) => setReason(event.currentTarget.value)}
          maxLength={ReopenReasonMaxLength}
          minRows={3}
          autosize
          data-autofocus
          data-testid="document-period-reopen-reason"
        />

        <DateTimePicker
          label={t('document.reopen.until')}
          description={t('document.reopen.untilHint')}
          required
          value={until}
          onChange={setUntil}
          minDate={new Date()}
          valueFormat="YYYY-MM-DD HH:mm"
          locale={calendarLocale(language())}
          error={untilInvalid ? t('document.reopen.untilInvalid') : undefined}
          data-testid="document-period-reopen-until"
        />

        {mutation.error !== null && <ErrorAlert error={mutation.error} />}

        <Group justify="flex-end" mt="xs">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            disabled={reasonMissing || untilInvalid}
            loading={loading}
            onClick={() => {
              if (!mutation.isPending) mutation.mutate();
            }}
            data-testid="document-period-reopen-confirm"
          >
            {t('document.reopen.confirm')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}

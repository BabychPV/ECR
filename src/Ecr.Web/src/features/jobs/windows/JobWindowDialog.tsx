import { useEffect, useState, type JSX } from 'react';
import { Alert, Button, Stack, Text, TextInput, Textarea } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { formatDateTime } from '@/shared/format';
import { hasText, t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, DisabledReason, FormModal } from '@/shared/ui/FormModal';
import { showDone } from '@/shared/ui/notify';
import { useDebouncedFilter } from '@/shared/ui/useDebouncedFilter';
import { isJobTimeText, jobWindowsKey, previewJobWindow, saveJobWindow, type JobWindowPreview, type JobWindowView } from './jobWindowsApi';

/** The longest reason the server accepts (`JobWindowHandlers.MaxReasonLength`). */
const ReasonMaxLength = 300;

/** What will change: the next run, the window length, the overlap with the layout windows (a warning, not a refusal). */
function Preview({ preview }: { readonly preview: JobWindowPreview }): JSX.Element {
  const hours = Math.floor(preview.lengthMinutes / 60);
  const minutes = preview.lengthMinutes % 60;
  return (
    <Stack gap="xs" data-job-window-preview="">
      {preview.nextRunUtc != null && (
        <Text size="sm">
          {t('jobWindows.previewNext', {
            next: formatDateTime(preview.nextRunUtc),
            current: formatDateTime(preview.currentNextRunUtc),
          })}
        </Text>
      )}
      {preview.lengthMinutes > 0 && <Text size="sm">{t('jobWindows.previewLength', { hours, minutes })}</Text>}
      {preview.deploymentOverlaps.length > 0 && (
        <Alert color="statusWarning" data-job-window-overlap="">
          <Text size="sm">{t('jobWindows.previewOverlap', { windows: preview.deploymentOverlaps.join(', ') })}</Text>
        </Alert>
      )}
    </Stack>
  );
}

/**
 * ✎ integ-job-windows-screen: changing a job time - a field in the job-type form (`HH:mm-HH:mm` or `HH:mm`), a live preview of the consequences
 * (the next run, the length, the overlap with the layout windows - a warning), a MANDATORY reason (the security log).
 * The same technique as "System default…" of the projects window.
 */
export function JobWindowDialog({
  job,
  onClose,
}: {
  readonly job: JobWindowView | null;
  readonly onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const opened = job !== null;
  const [value, setValue] = useState('');
  const [reason, setReason] = useState('');

  // The fields - from the current value on every opening.
  useEffect(() => {
    if (job === null) return;
    setValue(job.value);
    setReason('');
  }, [job]);

  const kind = job?.kind ?? 'DailyAt';
  const trimmed = value.trim();
  const valid = isJobTimeText(kind, trimmed);
  const previewed = useDebouncedFilter(valid ? trimmed : null);
  const settled = previewed === trimmed;

  const preview = useQuery({
    queryKey: ['job-window-preview', job?.code, previewed],
    queryFn: () => previewJobWindow(job?.code ?? '', previewed ?? ''),
    enabled: opened && valid && previewed !== null,
    staleTime: 0,
    gcTime: 0,
  });

  const save = useMutation({
    // The failure is shown by the dialog banner - the global toast does not duplicate it.
    meta: { handled: true },
    mutationFn: (input: { code: string; value: string; reason: string }) => saveJobWindow(input.code, input.value, input.reason),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: jobWindowsKey });
      showDone(t('jobWindows.saved'));
      onClose();
    },
  });
  const saving = usePendingLoading(save.isPending);

  const invalidText = kind === 'Window' ? t('jobWindows.invalidWindow') : t('jobWindows.invalidStart');
  const changed = job !== null && trimmed !== job.value;
  const reasonGiven = reason.trim().length > 0;

  let disabledReason: string | null = null;
  if (!valid) disabledReason = invalidText;
  else if (!changed) disabledReason = t('projects.window.unchanged');
  else if (!settled || preview.data === undefined) disabledReason = t('projects.window.preview.wait');
  else if (!reasonGiven) disabledReason = t('projects.window.reasonNeeded');

  return (
    <FormModal
      opened={opened}
      onClose={onClose}
      size="lg"
      title={job === null ? '' : t('jobWindows.dialogTitle', { job: hasText(job.labelKey) ? t(job.labelKey) : job.code })}
      dirty={changed || reasonGiven}
    >
      <Stack gap="sm" data-job-window-dialog={job?.code ?? ''}>
        <TextInput
          label={kind === 'Window' ? t('jobWindows.windowLabel') : t('jobWindows.startLabel')}
          description={kind === 'Window' ? t('jobWindows.windowHint') : t('jobWindows.startHint')}
          value={value}
          onChange={(event) => setValue(event.currentTarget.value)}
          error={trimmed === '' || valid ? undefined : invalidText}
          ff="monospace"
          data-autofocus
          data-job-window-input=""
        />

        <Textarea
          required
          label={t('jobWindows.reason')}
          description={t('jobWindows.reasonHint')}
          value={reason}
          onChange={(event) => setReason(event.currentTarget.value)}
          maxLength={ReasonMaxLength}
          minRows={2}
          autosize
          data-job-window-reason=""
        />

        <section aria-labelledby="job-window-preview-title" aria-live="polite">
          <Text size="sm" fw={600} id="job-window-preview-title" mb="xs">
            {t('jobWindows.preview')}
          </Text>
          {preview.error !== null && <ErrorAlert error={preview.error} onRetry={() => void preview.refetch()} />}
          {preview.error === null && (!valid || !settled || preview.data === undefined) && (
            <Text size="sm" c="dimmed">
              {valid ? t('projects.window.preview.wait') : invalidText}
            </Text>
          )}
          {preview.error === null && valid && settled && preview.data !== undefined && <Preview preview={preview.data} />}
        </section>

        {save.error !== null && <ErrorAlert error={save.error} />}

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
                // ⛔ B149 (KIT §6.9): the button of a closed `Modal` changes nothing; and one request at a time.
                if (job === null || save.isPending || disabledReason !== null) return;
                save.mutate({ code: job.code, value: trimmed, reason: reason.trim() });
              }}
            >
              {t('common.save')}
            </Button>
          </DisabledReason>
        </DialogFooter>
      </Stack>
    </FormModal>
  );
}

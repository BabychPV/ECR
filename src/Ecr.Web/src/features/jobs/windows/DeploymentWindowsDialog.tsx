import { useEffect, useRef, useState, type JSX } from 'react';
import { Button, Stack, TextInput, Textarea } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, DisabledReason, FormModal } from '@/shared/ui/FormModal';
import { showDone } from '@/shared/ui/notify';
import { isDeploymentWindowsText, jobWindowsKey, saveDeploymentWindows, type DeploymentWindowsView } from './jobWindowsApi';

/** Найдовша причина, яку приймає сервер (`JobWindowHandlers.MaxReasonLength`). */
const ReasonMaxLength = 300;

/**
 * ✎ огляд #1307 (HIGH): зміна вікон викладки майданчика — перелік `HH:mm-HH:mm` через кому (порожньо — вікон немає) з
 * ОБОВ'ЯЗКОВОЮ причиною (журнал безпеки). Вікна — дані: код їх не знає, попередження про перетин рахує сервер.
 */
export function DeploymentWindowsDialog({
  view,
  onClose,
}: {
  readonly view: DeploymentWindowsView | null;
  readonly onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const opened = view !== null;
  const [value, setValue] = useState('');
  const [reason, setReason] = useState('');

  useEffect(() => {
    if (view === null) return;
    setValue(view.value);
    setReason('');
  }, [view]);

  // ✎ fx-jobwin-dialog-flash AC-1: після Save батько скидає `view` в `null`, а діалог ще кілька кадрів закривається з уже
  // збереженим текстом — межа 0 робила його «недійсним», і на мить світилося червоне «at most 0 windows». Межа лишається
  // останньою відомою (з відкриття), а повідомлення валідації показується лише в відкритому діалозі.
  const lastMax = useRef(0);
  if (view !== null) lastMax.current = view.maxCount;
  const max = view?.maxCount ?? lastMax.current;
  const trimmed = value.trim();
  const valid = isDeploymentWindowsText(trimmed, max);

  const save = useMutation({
    // Відмову показує банер діалогу — глобальний тост її не дублює.
    meta: { handled: true },
    mutationFn: (input: { value: string; reason: string }) => saveDeploymentWindows(input.value, input.reason),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: jobWindowsKey });
      showDone(t('jobWindows.deploymentSaved'));
      onClose();
    },
  });
  const saving = usePendingLoading(save.isPending);

  const invalidText = t('jobWindows.deploymentInvalid', { max });
  const changed = view !== null && trimmed !== view.value;
  const reasonGiven = reason.trim().length > 0;

  let disabledReason: string | null = null;
  if (!valid) disabledReason = invalidText;
  else if (!changed) disabledReason = t('projects.window.unchanged');
  else if (!reasonGiven) disabledReason = t('projects.window.reasonNeeded');

  return (
    <FormModal
      opened={opened}
      onClose={onClose}
      size="lg"
      title={t('jobWindows.deploymentDialogTitle')}
      dirty={changed || reasonGiven}
    >
      <Stack gap="sm" data-deployment-windows-dialog="">
        <TextInput
          label={t('jobWindows.deploymentLabel')}
          description={t('jobWindows.deploymentFieldHint', { max })}
          value={value}
          onChange={(event) => setValue(event.currentTarget.value)}
          error={valid || !opened ? undefined : invalidText}
          ff="monospace"
          data-autofocus
          data-deployment-windows-input=""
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
          data-deployment-windows-reason=""
        />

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
                // ⛔ B149 (KIT §6.9): кнопка закритого `Modal` нічого не міняє; і один запит за раз.
                if (view === null || save.isPending || disabledReason !== null) return;
                save.mutate({ value: trimmed, reason: reason.trim() });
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

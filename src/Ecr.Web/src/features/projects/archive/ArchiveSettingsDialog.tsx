import { useEffect, useState, type JSX } from 'react';
import { Alert, Button, Stack, Switch, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, DisabledReason, FormModal } from '@/shared/ui/FormModal';
import { showDone } from '@/shared/ui/notify';
import {
  archiveTransferPreviewKey,
  fetchArchiveTransferPreview,
  fetchProjectArchiveSettings,
  projectArchiveSettingsKey,
  saveProjectArchiveSettings,
} from './archiveSettingsApi';

/**
 * ✎ project-window (етап 7, порція 2, P1): системні перемикачі архіву — автопозначка «заархівовано» після закриття вікна
 * і нічне перенесення повністю готового року в архів. `GET/PUT /api/v1/settings/project-archive`, глобальне
 * `Project.Manage`.
 *
 * ⚠ Перемикачі діють на ВСІ проєкти: попередження видно завжди. Типові, коли значення ще не задавали: обидва
 * увімкнені (рішення власника 15.12) — їх показує сервер, клієнт не вгадує.
 * Сервер шле лише змінене (`null` — не змінювати), тож випадкове збереження не створює рядка перенесення.
 * ✎ archive-tails: розділ «що буде перенесено найближчої ночі» — `GET …/transfer-preview`, лише відкритим діалогом.
 */
export function ArchiveSettingsDialog({
  opened,
  onClose,
}: {
  readonly opened: boolean;
  readonly onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const settings = useQuery({
    queryKey: projectArchiveSettingsKey,
    queryFn: fetchProjectArchiveSettings,
    enabled: opened,
    staleTime: 0,
  });
  const saved = settings.data;

  const [autoMark, setAutoMark] = useState(true);
  const [transfer, setTransfer] = useState(true);
  const [filled, setFilled] = useState(false);

  // Поля — зі збереженого при КОЖНОМУ відкритті (щойно воно прочитане); фонове перечитування набраного не стирає.
  useEffect(() => {
    if (!opened) setFilled(false);
  }, [opened]);
  useEffect(() => {
    if (!opened || filled || saved === undefined) return;
    setAutoMark(saved.autoMark);
    setTransfer(saved.transferEnabled);
    setFilled(true);
  }, [opened, filled, saved]);

  const save = useMutation({
    meta: { handled: true },
    mutationFn: saveProjectArchiveSettings,
    onSuccess: async (next) => {
      queryClient.setQueryData(projectArchiveSettingsKey, next);
      // Панель готовності проєкту показує стан автопозначки.
      await queryClient.invalidateQueries({
        predicate: (query) => query.queryKey[0] === 'projects' && query.queryKey[2] === 'archive-readiness',
      });
      showDone(t('projects.archiveSettings.saved'));
      onClose();
    },
  });
  const saving = usePendingLoading(save.isPending);

  const autoMarkChanged = saved !== undefined && autoMark !== saved.autoMark;
  const transferChanged = saved !== undefined && transfer !== saved.transferEnabled;
  const changed = autoMarkChanged || transferChanged;

  let disabledReason: string | null = null;
  if (saved === undefined) disabledReason = t('projects.archiveSettings.loading');
  else if (!changed) disabledReason = t('projects.archiveSettings.unchanged');

  return (
    <FormModal opened={opened} onClose={onClose} title={t('projects.archiveSettings.title')} dirty={changed}>
      <Stack gap="sm" data-archive-settings-dialog="">
        <Text size="sm" c="dimmed" data-dialog-intro="">
          {t('projects.archiveSettings.actionDesc')}
        </Text>
        <Alert color="statusWarning" variant="light" data-archive-settings-warning="">
          {t('projects.archiveSettings.allProjects')}
        </Alert>

        {settings.error !== null && <ErrorAlert error={settings.error} onRetry={() => void settings.refetch()} />}

        <Switch
          label={t('projects.archiveSettings.autoMark')}
          description={t('projects.archiveSettings.autoMarkHint')}
          disabled={saved === undefined}
          checked={autoMark}
          onChange={(event) => setAutoMark(event.currentTarget.checked)}
        />
        <Switch
          label={t('projects.archiveSettings.transfer')}
          description={t('projects.archiveSettings.transferHint')}
          disabled={saved === undefined}
          checked={transfer}
          onChange={(event) => setTransfer(event.currentTarget.checked)}
        />
        {saved !== undefined && !transfer && (
          <Text size="sm" c="dimmed" data-archive-transfer-off="">
            {t('projects.archiveSettings.transferOff')}
          </Text>
        )}

        <TransferPreview opened={opened} />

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
                if (!opened || save.isPending || disabledReason !== null) return;
                save.mutate({
                  autoMark: autoMarkChanged ? autoMark : null,
                  transferEnabled: transferChanged ? transfer : null,
                });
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

/**
 * ✎ archive-tails: що нічне перенесення забрало б найближчої ночі — рік → проєкти (усі проєкти року переїжджають разом).
 * Лише читання; запит — щоразу, як діалог відкривають (план залежить від готовності, що змінюється протягом дня).
 */
function TransferPreview({ opened }: { readonly opened: boolean }): JSX.Element {
  const preview = useQuery({
    queryKey: archiveTransferPreviewKey,
    queryFn: fetchArchiveTransferPreview,
    enabled: opened,
    staleTime: 0,
  });
  const data = preview.data;

  return (
    <Stack gap="xs" data-archive-transfer-preview="">
      <Text size="sm" fw={600}>
        {t('projects.archiveTransferPreview.title')}
      </Text>
      {preview.error !== null && <ErrorAlert error={preview.error} onRetry={() => void preview.refetch()} />}
      {data === undefined && preview.error === null && (
        <Text size="sm" c="dimmed">
          {t('projects.archiveTransferPreview.loading')}
        </Text>
      )}
      {data !== undefined && data.years.length === 0 && (
        <Text size="sm" c="dimmed" data-archive-transfer-preview-empty="">
          {t('projects.archiveTransferPreview.empty')}
        </Text>
      )}
      {data !== undefined && data.years.length > 0 && !data.transferEnabled && (
        <Text size="sm" c="dimmed" data-archive-transfer-preview-off="">
          {t('projects.archiveTransferPreview.off')}
        </Text>
      )}
      {data?.years.map((year) => (
        <Text size="sm" key={year.year} data-archive-transfer-preview-year={year.year}>
          {t('projects.archiveTransferPreview.year', {
            year: year.year,
            projects: year.projects.map((project) => project.code).join(', '),
          })}
        </Text>
      ))}
      {/* ✎ restore-tails: рік із чекаючим поверненням з архіву — не переїде цієї ночі (причина з сервера). */}
      {data?.blocked.map((year) => (
        <Text size="sm" c="dimmed" key={`blocked-${year.year}`} data-archive-transfer-preview-blocked={year.year}>
          {/* Єдина причина блокування з сервера — ключ літералом (сторож EndpointCoverage). */}
          {t('projects.archiveTransferPreview.restorePending', {
            year: year.year,
            projects: year.projects.map((project) => project.code).join(', '),
          })}
        </Text>
      ))}
    </Stack>
  );
}

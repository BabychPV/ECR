import { useEffect, useState, type JSX } from 'react';
import { Alert, Button, Stack, Switch, Text } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, DisabledReason, FormModal } from '@/shared/ui/FormModal';
import { showDone } from '@/shared/ui/notify';
import { fetchProjectArchiveSettings, projectArchiveSettingsKey, saveProjectArchiveSettings } from './archiveSettingsApi';

/**
 * ✎ project-window (етап 7, порція 2, P1): системні перемикачі архіву — автопозначка «заархівовано» після закриття вікна
 * і нічне перенесення повністю готового року в архів. `GET/PUT /api/v1/settings/project-archive`, глобальне
 * `Project.Manage`.
 *
 * ⚠ Перемикачі діють на ВСІ проєкти: попередження видно завжди. Типові, коли значення ще не задавали: автопозначка
 * вимкнена, перенесення увімкнене (рішення власника 15.12) — їх показує сервер, клієнт не вгадує.
 * Сервер шле лише змінене (`null` — не змінювати), тож випадкове збереження не створює рядка перенесення.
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

  const [autoMark, setAutoMark] = useState(false);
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

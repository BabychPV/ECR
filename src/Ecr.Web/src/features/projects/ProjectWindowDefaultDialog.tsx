import { useEffect, useState, type JSX } from 'react';
import { Alert, Button, List, NumberInput, Stack, Switch, Text, Textarea } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, DisabledReason, FormModal } from '@/shared/ui/FormModal';
import { showDone } from '@/shared/ui/notify';
import { useDebouncedFilter } from '@/shared/ui/useDebouncedFilter';
import { projectsQuery } from './allProjects';
import {
  fetchProjectWindowSettings,
  previewProjectWindowSettings,
  saveProjectWindowSettings,
  type ProjectWindowSettingsPreview,
} from './windowApi';
import { dayText, windowLastDay } from './windowModel';

/** Найдовша причина, яку приймає сервер (`ProjectWindowSettingsHandlers.MaxReasonLength`). */
const ReasonMaxLength = 300;

/** Ключ читання системних налаштувань вікна — ПОЗА префіксом `['projects']` (його інвалідує збереження). */
export const projectWindowDefaultKey = ['project-window-default'] as const;

/**
 * Наслідки зміни типового — те, що порахував сервер (`POST /settings/project-window/preview`): проєкти «як у системі»,
 * вікно яких зсунеться; проєкти із завершеним роком, що збережуть своє вікно; шаблони, ширші за нове вікно свого проєкту
 * (тоді збереження відмовить).
 */
function Preview({
  preview,
  zoneOf,
}: {
  readonly preview: ProjectWindowSettingsPreview;
  readonly zoneOf: (projectId: number) => string;
}): JSX.Element {
  // Кінець вікна сервер віддає виключною межею (UTC) — на екрані це останній день включно, датою майданчика проєкту.
  const lastDay = (projectId: number, endsAtUtc: string): string =>
    dayText(windowLastDay(endsAtUtc, zoneOf(projectId)) ?? endsAtUtc);

  return (
    <Stack gap="xs">
      {preview.moving.length === 0 ? (
        <Text size="sm" c="dimmed" data-window-default-moving-none="">
          {t('projects.windowDefault.preview.movingNone')}
        </Text>
      ) : (
        <div>
          <Text size="sm">{t('projects.windowDefault.preview.moving')}</Text>
          <List size="sm" data-window-default-moving="">
            {preview.moving.map((project) => (
              <List.Item key={project.projectId}>
                {t('projects.windowDefault.preview.project', {
                  project: project.code,
                  before: lastDay(project.projectId, project.windowEndsAtBeforeUtc),
                  after: lastDay(project.projectId, project.windowEndsAtAfterUtc),
                })}
              </List.Item>
            ))}
          </List>
        </div>
      )}

      {preview.frozen.length > 0 && (
        <div>
          <Text size="sm">{t('projects.windowDefault.preview.frozen')}</Text>
          <List size="sm" data-window-default-frozen="">
            {preview.frozen.map((project) => (
              <List.Item key={project.projectId}>
                {t('projects.windowDefault.preview.frozenProject', {
                  project: project.code,
                  date: lastDay(project.projectId, project.windowEndsAtBeforeUtc),
                })}
              </List.Item>
            ))}
          </List>
        </div>
      )}

      {preview.blocking.length > 0 && (
        <Alert color="statusError" role="alert" title={t('projects.window.preview.blockedTitle')} data-window-default-blocked="">
          <Text size="sm">{t('projects.window.preview.blockedHint')}</Text>
          <List size="sm">
            {preview.blocking.map((template) => (
              <List.Item key={template.projectTemplateId}>
                {t('projects.windowDefault.preview.blockedTemplate', {
                  project: template.projectCode,
                  template: template.templateCode,
                  days: template.windowOffsetDays,
                })}
              </List.Item>
            ))}
          </List>
        </Alert>
      )}
    </Stack>
  );
}

/**
 * ✎ project-window (етап 2, §5.3 п. 5; рішення 13.12 — глобальне `Project.Manage`): системне типове вікна проєктів —
 * число днів після кінця року, яке успадковують проєкти «як у системі», і перемикач автоматичного повторного відкриття
 * закритих місяців після кінця року. ОБОВ'ЯЗКОВА причина й перегляд наслідків живцем; шаблон, ширший за нове вікно свого
 * проєкту, вимикає «Save» (сервер однаково відмовив би `409 templateWindowWider`).
 */
export function ProjectWindowDefaultDialog({
  opened,
  onClose,
}: {
  readonly opened: boolean;
  readonly onClose: () => void;
}): JSX.Element {
  const queryClient = useQueryClient();
  const settings = useQuery({
    queryKey: projectWindowDefaultKey,
    queryFn: fetchProjectWindowSettings,
    enabled: opened,
    staleTime: 0,
  });
  // Пояс проєкту — з уже прочитаного переліку проєктів (дати кінця вікна показуються датою майданчика).
  const projects = useQuery({ ...projectsQuery, enabled: opened });
  const zoneOf = (projectId: number): string =>
    projects.data?.items.find((project) => project.id === projectId)?.timeZoneId ?? 'UTC';

  const saved = settings.data;
  const [days, setDays] = useState<number | null>(null);
  const [reopen, setReopen] = useState(true);
  const [reason, setReason] = useState('');
  const [filled, setFilled] = useState(false);

  // Поля — зі збереженого при КОЖНОМУ відкритті (щойно воно прочитане); фонове перечитування набраного не стирає.
  useEffect(() => {
    if (!opened) setFilled(false);
  }, [opened]);
  useEffect(() => {
    if (!opened || filled || saved === undefined) return;
    setDays(saved.offsetDays);
    setReopen(saved.yearEndAutoReopen);
    setReason('');
    setFilled(true);
  }, [opened, filled, saved]);

  const min = saved?.minOffsetDays ?? 0;
  const max = saved?.maxOffsetDays;
  const daysValid =
    days !== null && Number.isInteger(days) && days >= min && (max === undefined || days <= max);
  // Перегляд — після паузи в наборі, а не на кожну цифру.
  const previewed = useDebouncedFilter(daysValid ? days : null);
  const settled = previewed === days;

  const preview = useQuery({
    queryKey: ['project-window-default-preview', previewed],
    queryFn: () => previewProjectWindowSettings({ offsetDays: previewed ?? 0 }),
    enabled: opened && saved !== undefined && daysValid && previewed !== null,
    staleTime: 0,
    gcTime: 0,
  });

  const save = useMutation({
    // Відмову показує банер діалогу — глобальний тост її не дублює.
    meta: { handled: true },
    mutationFn: saveProjectWindowSettings,
    onSuccess: async (result) => {
      // Відповідь уже несе нові налаштування — наступне відкриття не покаже старі числа.
      queryClient.setQueryData(projectWindowDefaultKey, result.current);
      await Promise.all([
        // Вікна проєктів «як у системі» зсунулись: перелік проєктів, шаблони проєктів і календарі.
        queryClient.invalidateQueries({ queryKey: projectsQuery.queryKey }),
        queryClient.invalidateQueries({ queryKey: ['periods'] }),
      ]);
      showDone(t('projects.windowDefault.saved'));
      onClose();
    },
  });
  const saving = usePendingLoading(save.isPending);

  const daysChanged = saved !== undefined && days !== saved.offsetDays;
  const reopenChanged = saved !== undefined && reopen !== saved.yearEndAutoReopen;
  const changed = daysChanged || reopenChanged;
  const blocked = (preview.data?.blocking.length ?? 0) > 0;
  const reasonGiven = reason.trim().length > 0;
  const range = max === undefined ? '' : t('projects.windowDefault.daysRange', { min, max });

  let disabledReason: string | null = null;
  if (saved === undefined) disabledReason = t('projects.window.preview.wait');
  else if (!daysValid) disabledReason = range;
  else if (!changed) disabledReason = t('projects.window.unchanged');
  else if (!settled || preview.data === undefined) disabledReason = t('projects.window.preview.wait');
  else if (blocked) disabledReason = t('projects.window.preview.blockedTitle');
  else if (!reasonGiven) disabledReason = t('projects.window.reasonNeeded');

  return (
    <FormModal
      opened={opened}
      onClose={onClose}
      size="lg"
      title={t('projects.windowDefault.title')}
      dirty={changed || reasonGiven}
    >
      <Stack gap="sm" data-project-window-default-dialog="">
        <Text size="sm" c="dimmed" data-dialog-intro="">
          {t('projects.windowDefault.actionDesc')}
        </Text>
        <Text size="sm" c="dimmed">
          {t('projects.windowDefault.hint')}
        </Text>

        {settings.error !== null && <ErrorAlert error={settings.error} onRetry={() => void settings.refetch()} />}

        <NumberInput
          label={t('projects.windowDefault.days')}
          description={range}
          min={min}
          {...(max === undefined ? {} : { max })}
          allowDecimal={false}
          allowNegative={false}
          disabled={saved === undefined}
          value={days ?? ''}
          onChange={(value) => setDays(typeof value === 'number' ? value : null)}
          error={saved === undefined || daysValid ? undefined : range}
          data-autofocus
        />

        <Switch
          label={t('projects.windowDefault.reopen')}
          description={t('projects.windowDefault.reopenHint')}
          disabled={saved === undefined}
          checked={reopen}
          onChange={(event) => setReopen(event.currentTarget.checked)}
        />

        <Textarea
          required
          label={t('projects.window.reason')}
          description={t('projects.windowDefault.reasonHint')}
          value={reason}
          onChange={(event) => setReason(event.currentTarget.value)}
          maxLength={ReasonMaxLength}
          minRows={2}
          autosize
        />

        <section aria-labelledby="project-window-default-preview-title" aria-live="polite" data-window-default-preview="">
          <Text size="sm" fw={600} id="project-window-default-preview-title" mb="xs">
            {t('projects.window.preview.title')}
          </Text>
          {preview.error !== null && <ErrorAlert error={preview.error} onRetry={() => void preview.refetch()} />}
          {preview.error === null && (!daysValid || !settled || preview.data === undefined) && (
            <Text size="sm" c="dimmed" data-window-default-preview-pending="">
              {saved !== undefined && !daysValid ? range : t('projects.window.preview.wait')}
            </Text>
          )}
          {preview.error === null && daysValid && settled && preview.data !== undefined && (
            <Preview preview={preview.data} zoneOf={zoneOf} />
          )}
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
                // ⛔ B149 (KIT §6.9): кнопка закритого `Modal` (~200 мс у DOM) нічого не міняє; і один запит за раз.
                if (!opened || save.isPending || disabledReason !== null || days === null) return;
                save.mutate({
                  offsetDays: days,
                  reason: reason.trim(),
                  // `null` — перемикач не чіпати: сервер не пише подію про те, що не змінилось.
                  yearEndAutoReopen: reopenChanged ? reopen : null,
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

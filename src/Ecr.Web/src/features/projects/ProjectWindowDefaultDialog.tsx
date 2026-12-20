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

/** Longest reason the server accepts (`ProjectWindowSettingsHandlers.MaxReasonLength`). */
const ReasonMaxLength = 300;

/** Read key of the system window settings — OUTSIDE the `['projects']` prefix (saving invalidates it). */
export const projectWindowDefaultKey = ['project-window-default'] as const;

/**
 * Consequences of changing the default — what the server computed (`POST /settings/project-window/preview`): "as in the system" projects
 * whose window will shift; projects with a finished year that keep their window; templates wider than the new window of their project
 * (then saving is refused).
 */
function Preview({
  preview,
  zoneOf,
}: {
  readonly preview: ProjectWindowSettingsPreview;
  readonly zoneOf: (projectId: number) => string;
}): JSX.Element {
  // The server returns the window end as an exclusive boundary (UTC) — on screen it is the last day inclusive, as the project's site date.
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
 * ✎ project-window (stage 2, §5.3 item 5; decision 13.12 — global `Project.Manage`): the system default project window —
 * the number of days after the year end inherited by "as in the system" projects, and the switch for automatically reopening
 * closed months after the year end. A MANDATORY reason and a live consequence preview; a template wider than the new window of its
 * project disables "Save" (the server would refuse with `409 templateWindowWider` anyway).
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
  // The project's zone — from the already read project list (window end dates are shown as a site date).
  const projects = useQuery({ ...projectsQuery, enabled: opened });
  const zoneOf = (projectId: number): string =>
    projects.data?.items.find((project) => project.id === projectId)?.timeZoneId ?? 'UTC';

  const saved = settings.data;
  const [days, setDays] = useState<number | null>(null);
  const [reopen, setReopen] = useState(true);
  const [reason, setReason] = useState('');
  const [filled, setFilled] = useState(false);

  // Fields come from the stored values on EVERY opening (as soon as read); a background re-read does not erase what was typed.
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
  // The preview — after a typing pause, not on every digit.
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
    // The refusal is shown by the dialog banner — the global toast does not duplicate it.
    meta: { handled: true },
    mutationFn: saveProjectWindowSettings,
    onSuccess: async (result) => {
      // The response already carries the new settings — the next opening will not show the old numbers.
      queryClient.setQueryData(projectWindowDefaultKey, result.current);
      await Promise.all([
        // The windows of "as in the system" projects shifted: the project list, project templates and calendars.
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
                // ⛔ B149 (KIT §6.9): the button of a closed `Modal` (~200 ms in the DOM) changes nothing; and one request at a time.
                if (!opened || save.isPending || disabledReason !== null || days === null) return;
                save.mutate({
                  offsetDays: days,
                  reason: reason.trim(),
                  // `null` — leave the switch alone: the server does not write an event for what did not change.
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

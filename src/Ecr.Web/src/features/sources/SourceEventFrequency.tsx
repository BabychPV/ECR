import { useState, type JSX } from 'react';
import { Button, Group, Loader, Select, Stack, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import {
  createCollectionSchedule,
  updateCollectionSchedule,
  type CollectionSchedule,
} from '@/features/integration/scheduleApi';
import { collectionSchedulesKey, useCollectionSchedules } from '@/features/integration/useCollectionSchedules';
import { DataSourcesQueryKey } from '@/features/integration/dataSourcesKey';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { keptRead } from '@/shared/ui/keptRead';
import { t } from '@/shared/i18n';
import { cronOfFrequency, DefaultEventFrequency, EventFrequencies, frequencyOfCron } from './eventFrequency';

/** `Select` value for a cron outside the set of frequencies. */
const Custom = 'custom';

const HintId = 'source-event-frequency-hint';

/** Frequency label as KEY LITERALS: the `EndpointCoverageTests` guard does not know what reaches `t(variable)`. */
function frequencyLabel(value: string): string {
  switch (value) {
    case 'PT5M':
      return t('sourceEvents.frequency.m5');
    case 'PT15M':
      return t('sourceEvents.frequency.m15');
    case 'PT30M':
      return t('sourceEvents.frequency.m30');
    case 'PT1H':
      return t('sourceEvents.frequency.h1');
    case 'PT2H':
      return t('sourceEvents.frequency.h2');
    case 'PT6H':
      return t('sourceEvents.frequency.h6');
    case 'PT12H':
      return t('sourceEvents.frequency.h12');
    default:
      return t('sourceEvents.frequency.d1');
  }
}

/**
 * PI event sync frequency of the template entity (Q-2, person 06.11: "this must be a setting parameter in the UI").
 *
 * ⚠ Writes the same collection schedule (`/api/v1/collection-schedules`) as the "Schedule" tab: if there is no schedule, creates one
 * (enabled); if there is, changes only the cron, keeping state, window and dependency. The server itself puts the schedule in the scheduler,
 * and collection of the event template entity starts the event sync (`CollectionJob` → `SourceEventSyncJob`).
 *
 * ⛔ With no schedule the sync runs only manually and after the sheet returns; then the default frequency (hourly) is chosen with
 * a "save" hint, rather than a silent "hourly" that does not actually exist.
 */
export function SourceEventFrequency({
  sourceEntityId,
  dataSource,
}: {
  readonly sourceEntityId: number;
  readonly dataSource: string;
}): JSX.Element {
  const queryClient = useQueryClient();
  const schedules = useCollectionSchedules(dataSource);
  const [draft, setDraft] = useState<string | null>(null);

  const save = useMutation({
    mutationFn: ({ base, cron }: { base: CollectionSchedule | null; cron: string }) =>
      base === null
        ? createCollectionSchedule({ sourceEntityId, cron, isEnabled: true })
        : updateCollectionSchedule(
            base.id,
            { cron, isEnabled: base.isEnabled, lookbackDays: base.lookbackDays },
            base.rowVersion,
          ),
    onSuccess: (saved) => {
      queryClient.setQueryData<CollectionSchedule[]>(collectionSchedulesKey(dataSource), (rows) => [
        ...(rows ?? []).filter((row) => row.sourceEntityId !== sourceEntityId),
        saved,
      ]);
      void queryClient.invalidateQueries({ queryKey: DataSourcesQueryKey });
      void queryClient.invalidateQueries({ queryKey: collectionSchedulesKey('') });
      setDraft(null);
      notifications.show({ message: t('schedule.saved') });
    },
    onError: () => void queryClient.invalidateQueries({ queryKey: collectionSchedulesKey(dataSource) }),
  });

  // FR-14.26: a deferred spinner (no flicker on a fast response), not an immediate one.
  const saveLoading = usePendingLoading(save.isPending);

  const { lost, notice } = keptRead(schedules);
  if (lost !== null) return lost;
  if (schedules.data === undefined) return <Loader size="sm" role="status" aria-label={t('common.loading')} />;

  const schedule = schedules.data.find((row) => row.sourceEntityId === sourceEntityId) ?? null;
  const stored = schedule === null ? null : (frequencyOfCron(schedule.cron) ?? Custom);
  const value = draft ?? stored ?? DefaultEventFrequency;
  const cron = cronOfFrequency(value);
  const dirty = schedule === null || (value !== stored && cron !== undefined);

  const options = EventFrequencies.map((item) => ({ value: item.value, label: frequencyLabel(item.value) }));
  if (stored === Custom && schedule !== null) {
    options.push({ value: Custom, label: t('sourceEvents.frequency.custom', { cron: schedule.cron }) });
  }

  return (
    <Stack gap="xs" data-source-event-frequency={sourceEntityId} data-frequency-stored={stored ?? ''}>
      {notice}
      <Group align="flex-end" gap="sm">
        <Select
          label={t('sourceEvents.frequency.label')}
          data={options}
          aria-describedby={HintId}
          value={value}
          allowDeselect={false}
          onChange={(next) => setDraft(next)}
          data-source-event-frequency-select=""
        />
        <Button
          onClick={() => cron !== undefined && save.mutate({ base: schedule, cron })}
          disabled={!dirty || cron === undefined}
          loading={saveLoading}
          data-source-event-frequency-save=""
        >
          {t('sourceEvents.frequency.save')}
        </Button>
      </Group>
      {/* ✎ fx-b82-ui-meds: the hint is under the "choice + button" row, not in the choice description: otherwise the button aligned to the hint rather than to the field. */}
      <Text size="xs" c="dimmed" id={HintId} data-source-event-frequency-hint="">
        {t('sourceEvents.frequency.hint')}
      </Text>
      {schedule === null && (
        <Text size="sm" c="dimmed" data-source-event-frequency-none="">
          {t('sourceEvents.frequency.none')}
        </Text>
      )}
      {schedule !== null && !schedule.isEnabled && (
        <Text size="sm" c="dimmed" data-source-event-frequency-off="">
          {t('sources.scheduleOff')}
        </Text>
      )}
      {save.isError && <ErrorAlert error={save.error} />}
    </Stack>
  );
}

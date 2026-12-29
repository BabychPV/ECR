import { useEffect, useId, useRef, useState, type JSX } from 'react';
import {
  Alert,
  Button,
  Code,
  Group,
  Loader,
  NumberInput,
  Select,
  Stack,
  Switch,
  Text,
  TextInput,
} from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import {
  createCollectionSchedule,
  deleteCollectionSchedule,
  updateCollectionSchedule,
  type CollectionSchedule,
} from '@/features/integration/scheduleApi';
import { checkCron } from '@/features/integration/cronFormat';
import {
  collectionSchedulesKey,
  useCollectionSchedules,
} from '@/features/integration/useCollectionSchedules';
import { DataSourcesQueryKey } from '@/features/integration/dataSourcesKey';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { keptRead } from '@/shared/ui/keptRead';
import { Timestamp } from '@/shared/ui/Timestamp';
import { t } from '@/shared/i18n';

/**
 * Collection schedule of one source entity (FR-14.3): view, set,
 * change, remove.
 *
 * ⚠ Self-contained: it reads and writes the schedule itself, from outside only
 * `sourceEntityId` and the connection code are needed (the list is read with the filter
 * `?dataSource=` and cached by it). The schedule contract is keyed EXACTLY by the source entity
 * (`CreateCollectionScheduleRequest.sourceEntityId`), not by the connection: the
 * `CollectionScheduleView` has no connection field.
 *
 * ⛔ Three states that cannot be merged into one:
 *  - a read refusal — `ErrorAlert` and NO form (`L10`): "no schedule"
 *    in place of a refusal would offer to create a second schedule on top of
 *    the existing one, and the server would answer `409`;
 *  - no schedule — the create form;
 *  - a schedule exists but the scheduler did NOT register it (`lastError`) — the reason is
 *    visible at first glance. A schedule that is silently not registered is worse than
 *    a missing one: the screen says "collection exists", but collection will never happen.
 */
export function CollectionScheduleTab({
  sourceEntityId,
  dataSource,
}: {
  sourceEntityId: number;

  /** Entity connection code: the list is read and cached exactly by it. */
  dataSource: string;
}): JSX.Element {
  const queryClient = useQueryClient();
  const schedules = useCollectionSchedules(dataSource);
  const schedulesKey = collectionSchedulesKey(dataSource);

  /*
   * ⚠ The save refusal lives HERE, not in the form: the form is remounted when
   * the row version changes (`key` below), and the refusal "saved but not
   * registered" (`422`) arrives exactly with the new version — in the form
   * it would vanish exactly when it must be shown.
   */
  const [failure, setFailure] = useState<unknown>(null);

  const conflict = failure instanceof EcrApiError && failure.problem.status === 409;

  const replaceRow = (next: CollectionSchedule | null, removedId?: number): void => {
    queryClient.setQueryData<CollectionSchedule[]>(schedulesKey, (rows) => {
      const rest = (rows ?? []).filter(
        (row) => row.sourceEntityId !== sourceEntityId && row.id !== removedId,
      );

      return next === null ? rest : [...rest, next];
    });
  };

  /*
   * ⛔ L9-30: creating and deleting a schedule change the connection's `collectionSchedules` counter
   * (`DataSourcesQueryKey`) — from it the connection drawer decides "in use" and disables
   * "Delete". Until then, after deleting the last schedule the button stayed disabled with the reason
   * "there are schedules", and after creating the first one it stayed active until `409`, until reload.
   */
  const countersChanged = (): void => {
    void queryClient.invalidateQueries({ queryKey: DataSourcesQueryKey });
    // The list on the Sources page shows the schedule of every item: it is kept under the key of "all connections".
    void queryClient.invalidateQueries({ queryKey: collectionSchedulesKey('') });
  };

  const onFailure = (error: unknown): void => {
    setFailure(error);

    // ⛔ On `409` the list is NOT re-read: a fresh row would remount the form
    // with someone else's values and a new version, and the next click on "Save" would silently
    // overwrite someone else's edit. The person re-reads with the button under the reason.
    //
    // ⚠ Re-read for the other refusals: `422 collectionScheduleNotApplied` means
    // the row is ALREADY saved (with a new version and `lastError`), and `404` — that
    // it is already gone.
    if (!(error instanceof EcrApiError && error.problem.status === 409)) {
      void queryClient.invalidateQueries({ queryKey: schedulesKey });
      // L9-30: `422` ("saved but not registered") created a row, and `404` on delete — the row is already gone:
      // in both cases the connection's schedule counter changed even though the mutation failed.
      countersChanged();
    }
  };

  const save = useMutation({
    mutationFn: ({ base, draft }: { base: CollectionSchedule | null; draft: ScheduleDraft }) =>
      base === null
        ? createCollectionSchedule({ sourceEntityId, ...draft })
        : updateCollectionSchedule(base.id, draft, base.rowVersion),
    onMutate: () => setFailure(null),
    onSuccess: (saved, { base }) => {
      replaceRow(saved);
      if (base === null) countersChanged();
      notifications.show({ message: t('schedule.saved') });
    },
    onError: onFailure,
  });

  const remove = useMutation({
    mutationFn: (base: CollectionSchedule) => deleteCollectionSchedule(base.id, base.rowVersion),
    onMutate: () => setFailure(null),
    onSuccess: (_, base) => {
      replaceRow(null, base.id);
      countersChanged();
      notifications.show({ message: t('schedule.removed') });
    },
    onError: onFailure,
  });

  // A name for the screen reader: a bare `Loader` announces nothing, and waiting is indistinguishable from emptiness.
  const { lost, notice } = keptRead(schedules);
  if (lost !== null) return lost;
  if (schedules.data === undefined) return <Loader size="sm" role="status" aria-label={t('common.loading')} />;

  const schedule = schedules.data.find((row) => row.sourceEntityId === sourceEntityId) ?? null;

  const reload = (): void => {
    setFailure(null);
    void schedules.refetch();
  };

  return (
    <Stack gap="sm" data-collection-schedule={sourceEntityId}>
      {notice}
      {failure !== null && (
        <Stack gap="xs">
          <ErrorAlert error={failure} />
          {conflict && (
            <Group gap="xs">
              <Button variant="default" onClick={reload}>
                {t('schedule.reload')}
              </Button>
            </Group>
          )}
        </Stack>
      )}

      <ScheduleForm
        // ⚠ A new row version — a new form: the draft always corresponds to the
        // row whose version it will send in `If-Match`.
        key={schedule === null ? 'new' : `${schedule.id}:${schedule.rowVersion}`}
        base={schedule}
        // A dependency is possible only on a schedule of the same connection (the list is already filtered
        // by it) and not on itself; the rest (cycles) is rejected by the server.
        candidates={schedules.data.filter((row) => row.id !== schedule?.id)}
        busy={save.isPending || remove.isPending}
        blocked={conflict}
        onSave={(draft) => save.mutate({ base: schedule, draft })}
        onRemove={() => {
          if (schedule !== null) remove.mutate(schedule);
        }}
      />
    </Stack>
  );
}

/**
 * What the form sends: cron, state and collection window and the dependency (FR-13.15):
 * `dependsOnScheduleId` — new, `clearDependency` — remove the existing; both absent — no change.
 */
interface ScheduleDraft {
  cron: string;
  isEnabled: boolean;
  lookbackDays: number;
  dependsOnScheduleId?: number;
  clearDependency?: boolean;
}

/*
 * Collection window limits, days — the same as `CollectionSchedule.Min/MaxLookbackDays`
 * on the server. ⚠ A repeat, not the source of truth: the server will answer `422` anyway,
 * the limits here are only so the reason is visible BEFORE the click.
 */
const LOOKBACK_MIN = 1;
const LOOKBACK_MAX = 366;

/** The window with which the server creates a schedule if the field did not come. */
const LOOKBACK_DEFAULT = 7;

function ScheduleForm({
  base,
  candidates,
  busy,
  blocked,
  onSave,
  onRemove,
}: {
  base: CollectionSchedule | null;
  /** Schedules that can be depended on. */
  candidates: readonly CollectionSchedule[];
  busy: boolean;
  /** A version conflict is unresolved — saving on top of it is not allowed. */
  blocked: boolean;
  onSave: (draft: ScheduleDraft) => void;
  onRemove: () => void;
}): JSX.Element {
  const [cron, setCron] = useState(base?.cron ?? '');
  const [isEnabled, setEnabled] = useState(base?.isEnabled ?? true);
  // ⚠ `NumberInput` returns '' on an empty field — that is not zero but "not entered".
  const [lookback, setLookback] = useState<number | string>(base?.lookbackDays ?? LOOKBACK_DEFAULT);
  const [confirming, setConfirming] = useState(false);
  // ⛔ WCAG 2.4.3: "Delete" disappears from the tree at the moment of the click — without a transfer focus fell to `body`, and
  // a keyboard user ended up at the top of the page. The confirmation takes focus to "Cancel"
  // (the safe action), and cancelling returns it to "Delete".
  const removeRef = useRef<HTMLButtonElement>(null);
  const cancelRef = useRef<HTMLButtonElement>(null);
  const confirmShown = useRef(false);
  const confirmTextId = useId();
  useEffect(() => {
    if (confirming) {
      confirmShown.current = true;
      cancelRef.current?.focus();
    } else if (confirmShown.current) {
      confirmShown.current = false;
      removeRef.current?.focus();
    }
  }, [confirming]);
  const initialDependency = base?.dependsOnScheduleId ?? null;
  const [dependsOn, setDependsOn] = useState<string | null>(
    initialDependency === null ? null : String(initialDependency),
  );
  const dependsOnId = dependsOn === null ? null : Number(dependsOn);

  const problem = checkCron(cron);
  const lookbackDays = typeof lookback === 'number' ? lookback : Number.NaN;
  const lookbackValid =
    Number.isInteger(lookbackDays) && lookbackDays >= LOOKBACK_MIN && lookbackDays <= LOOKBACK_MAX;
  const dirty =
    base === null ||
    cron !== base.cron ||
    isEnabled !== base.isEnabled ||
    lookbackDays !== base.lookbackDays ||
    dependsOnId !== initialDependency;

  return (
    <Stack gap="sm">
      {base === null ? (
        <Text size="sm" c="dimmed">
          {t('schedule.none')}
        </Text>
      ) : (
        <ScheduleState schedule={base} />
      )}

      <TextInput
        label={t('schedule.cron')}
        description={t('schedule.cronHint')}
        value={cron}
        onChange={(event) => setCron(event.currentTarget.value)}
        // ⛔ The reason is visible BEFORE the click, and the button is unavailable: the server would reject
        // this expression anyway, only later and after waiting.
        error={problem === null ? undefined : t(problem.key, problem.params)}
        spellCheck={false}
        autoComplete="off"
        ff="monospace"
      />

      <NumberInput
        label={t('schedule.lookbackDays')}
        description={t('schedule.lookbackHint')}
        value={lookback}
        onChange={setLookback}
        min={LOOKBACK_MIN}
        max={LOOKBACK_MAX}
        // ⚠ Without clamping: silently replacing 400 with 366 would mean saving not
        // what the person entered. The reason is visible, the button is unavailable.
        clampBehavior="none"
        allowDecimal={false}
        allowNegative={false}
        error={lookbackValid ? undefined : t('schedule.lookbackRange', { min: LOOKBACK_MIN, max: LOOKBACK_MAX })}
      />

      <Select
        label={t('schedule.dependsOn')}
        description={t('schedule.dependsOnHint')}
        placeholder={t('schedule.dependsOnNone')}
        // ⚠ "No dependency" is also a list option: the Mantine cross has `aria-hidden` and `tabIndex=-1`,
        // so there is otherwise no way to remove the dependency from the keyboard or screen reader.
        data={[
          { value: '', label: t('schedule.dependsOnNone') },
          ...candidates.map((row) => ({
            value: String(row.id),
            label: row.sourceEntityName ?? row.sourceEntityCode,
          })),
        ]}
        value={dependsOn}
        onChange={(value) => setDependsOn(value === '' ? null : value)}
        // "—": an empty choice removes the dependency (`clearDependency`).
        clearable
        data-schedule-depends-on=""
      />

      <Switch
        label={t('schedule.enabled')}
        checked={isEnabled}
        onChange={(event) => setEnabled(event.currentTarget.checked)}
      />

      <Group justify="space-between" gap="xs">
        {base !== null && !confirming && (
          <Button
            ref={removeRef}
            variant="subtle"
            color="statusError"
            onClick={() => setConfirming(true)}
            disabled={busy}
          >
            {t('common.delete')}
          </Button>
        )}

        {base !== null && confirming && (
          <Group gap="xs" role="group" aria-labelledby={confirmTextId}>
            <Text size="sm" id={confirmTextId}>
              {t('schedule.removeConfirm')}
            </Text>
            <Button
              color="statusError"
              variant="light"
              loading={busy}
              disabled={blocked}
              onClick={onRemove}
            >
              {t('common.delete')}
            </Button>
            <Button ref={cancelRef} variant="default" onClick={() => setConfirming(false)}>
              {t('common.cancel')}
            </Button>
          </Group>
        )}

        <Button
          ml="auto"
          loading={busy}
          disabled={problem !== null || !lookbackValid || !dirty || blocked}
          // ⛔ Sends exactly what is in the field: clamping is left to the server, and then
          // the stored value matches what the person saw.
          onClick={() =>
            onSave({
              cron,
              isEnabled,
              lookbackDays,
              // Only what changed: without changes the dependency on the server stays as is.
              ...(dependsOnId !== null && dependsOnId !== initialDependency
                ? { dependsOnScheduleId: dependsOnId }
                : {}),
              ...(dependsOnId === null && initialDependency !== null ? { clearDependency: true } : {}),
            })
          }
        >
          {base === null ? t('schedule.create') : t('common.save')}
        </Button>
      </Group>
    </Stack>
  );
}

/** State of an already created schedule: whether registered, when it last collected. */
function ScheduleState({ schedule }: { schedule: CollectionSchedule }): JSX.Element {
  return (
    <Stack gap="xs">
      {schedule.lastError !== null && (
        // ⚠ The reason text is raw scheduler text, not a catalog string:
        // the server puts the exception message into `LastError`. Hence — in `Code`:
        // it reads as a technical detail, not as an interface sentence.
        <Alert color="statusError" title={t('schedule.notApplied')} data-last-error="">
          <Stack gap="xs">
            <Code block>{schedule.lastError}</Code>
            <Text size="xs">
              <Timestamp value={schedule.lastErrorAt} />
            </Text>
          </Stack>
        </Alert>
      )}

      <Group gap="xs">
        <Text size="sm">{t('schedule.lastRun')}</Text>
        <Text size="sm">
          <Timestamp value={schedule.lastRunAt} fallback={t('sources.never')} />
        </Text>
      </Group>
    </Stack>
  );
}

import { useEffect, useState, type JSX } from 'react';
import { Alert, Button, Stack, Text, Textarea } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
// ⚠ The dialog itself loads via `import()` (Lifecycle tab) — the date field ships in its chunk, not in the page chunk (D-132).
import { DateOnlyInput } from '@/shared/dates/DateInputWithStyles';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, DisabledReason, FormModal } from '@/shared/ui/FormModal';
import { showDone } from '@/shared/ui/notify';
import { noteProject, projectsQuery } from '../allProjects';
import { archiveReadinessKey } from '../archiveReadinessApi';
import type { ProjectSummary } from '../projectYear';
import { addDays } from '../policyPreviewDates';
import { dayText } from '../windowModel';
import {
  MaxOffsetDays,
  SuggestedDaysAhead,
  daysBetween,
  minWindowLastDay,
  projectYearLastDay,
  siteToday,
  unarchiveProject,
  unarchiveStateKey,
  windowEndProblem,
  type UnarchiveStateView,
  type WindowEndProblem,
} from './unarchiveApi';

/** Longest reason the server accepts (`ProjectUnarchiving.MaxReasonLength`). */
const ReasonMaxLength = 400;

function problemText(problem: WindowEndProblem, minDate: string | null, maxDate: string | null): string {
  switch (problem) {
    case 'missing':
      return t('projects.unarchive.windowEndMissing');
    case 'tooEarly':
      return t('projects.unarchive.windowEndTooEarly', { minDate: dayText(minDate ?? '') });
    case 'tooLate':
      return t('projects.unarchive.windowEndTooLate', { maxDate: dayText(maxDate ?? '') });
    default:
      return t('projects.unarchive.windowUnknown');
  }
}

/**
 * ✎ project-window (stage 7, portion 2, P8b, §10.5): the "Restore from archive" dialog — consequences (owner decision #1: the year's data
 * returns from the archive storage at night, the year's archive copy is deleted, for all projects of the year), a mandatory reason
 * and a new last day of the window (≥ today + 7, suggestion +30 — П9). A year that was not transferred — the server restores at once.
 *
 * ⚠ A server refusal is shown by the dialog banner (keys `err.*.unarchive*` — seed P8a); the global toast does not duplicate it.
 */
export function UnarchiveDialog({
  opened,
  onClose,
  project,
  year,
}: {
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly project: ProjectSummary;
  readonly year: number | null;
}): JSX.Element {
  const queryClient = useQueryClient();
  const today = siteToday(project.timeZoneId);
  const yearLastDay = projectYearLastDay(project);
  const minDate = minWindowLastDay(today, yearLastDay);
  const maxDate = yearLastDay === null ? null : addDays(yearLastDay, MaxOffsetDays);
  const suggested = today === null ? '' : addDays(today, SuggestedDaysAhead);

  const [reason, setReason] = useState('');
  const [lastDay, setLastDay] = useState(suggested);

  // Fields are fresh on EVERY opening: the reason from last time must not stay.
  useEffect(() => {
    if (!opened) return;
    setReason('');
    setLastDay(suggested < (minDate ?? '') ? (minDate ?? '') : suggested);
    // Only opening resets the fields: a background re-read of the project must not erase what was typed.
  }, [opened]);

  const save = useMutation({
    meta: { handled: true },
    mutationFn: (offsetDays: number) => unarchiveProject(project.id, { reason: reason.trim(), windowOffsetDays: offsetDays }),
    onSuccess: (result, offsetDays) => {
      if (result.state === 'Returning' && result.jobId != null) {
        // The page shows the return at once and follows it to its end, also when the job is faster than the next answer of the server.
        queryClient.setQueryData<UnarchiveStateView>(unarchiveStateKey(project.id), {
          projectId: project.id,
          pending: null,
          // Whether he may stop it, the server says: it may be a return somebody else has started.
          return: {
            jobId: result.jobId, state: 'Queued', percent: 0, message: null, error: null, updatedAtUtc: new Date().toISOString(), mayStop: false,
          },
        });
      } else if (result.state === 'PendingRestore') {
        queryClient.setQueryData<UnarchiveStateView>(unarchiveStateKey(project.id), {
          projectId: project.id,
          pending: {
            requestId: result.restoreRequestId ?? 0, year: result.year, windowOffsetDays: offsetDays, requestedAtUtc: new Date().toISOString(), attempts: 0,
          },
          return: null,
        });
      } else {
        noteProject(queryClient, project.id, { status: 'Active' });
      }
      // F318: the page already shows the answer, so the dialog does not wait for the readings below: behind a lock of the job they take long.
      void Promise.all([
        // The `['projects']` prefix: the project list (state, window) and the nightly restore state of this project.
        queryClient.invalidateQueries({ queryKey: projectsQuery.queryKey }),
        queryClient.invalidateQueries({ queryKey: ['periods', project.id] }),
        queryClient.invalidateQueries({ queryKey: archiveReadinessKey(project.id) }),
        // The document page takes the project state from its own card (PSS-19a).
        queryClient.invalidateQueries({ queryKey: ['document'] }),
      ]);
      showDone(
        result.state === 'PendingRestore'
          ? t('projects.unarchive.scheduled')
          : result.state === 'Returning'
            ? t('projects.unarchiveReturn.started')
            : t('projects.unarchive.done', { code: project.code }),
      );
      onClose();
    },
  });
  const saving = usePendingLoading(save.isPending);

  const problem = windowEndProblem(lastDay, today, yearLastDay);
  const offset = problem === null && yearLastDay !== null ? daysBetween(yearLastDay, lastDay) : null;
  const reasonGiven = reason.trim().length > 0;
  let disabledReason: string | null = null;
  if (problem !== null) disabledReason = problemText(problem, minDate, maxDate);
  else if (!reasonGiven) disabledReason = t('projects.unarchive.reasonNeeded');

  return (
    <FormModal
      opened={opened}
      onClose={onClose}
      size="lg"
      title={t('projects.unarchive.title', { code: project.code })}
      dirty={reasonGiven}
    >
      <Stack gap="sm" data-unarchive-dialog="">
        <Alert color="statusWarning" variant="light" data-unarchive-consequence="">
          {t('projects.unarchive.consequence', { year: year ?? '—' })}
        </Alert>

        <Textarea
          required
          label={t('projects.unarchive.reason')}
          description={t('projects.unarchive.reasonHint')}
          value={reason}
          onChange={(event) => setReason(event.currentTarget.value)}
          maxLength={ReasonMaxLength}
          minRows={2}
          autosize
          data-autofocus
        />

        <div data-unarchive-window-end="">
          <DateOnlyInput
            label={t('projects.unarchive.windowEnd')}
            description={
              minDate === null
                ? undefined
                : t('projects.unarchive.windowEndHint', { minDate: dayText(minDate), suggested: dayText(suggested) })
            }
            value={lastDay}
            onChange={setLastDay}
          />
          {problem !== null && (
            <Text size="sm" c="statusError" mt="xs" data-unarchive-window-problem={problem}>
              {problemText(problem, minDate, maxDate)}
            </Text>
          )}
        </div>

        {save.error !== null && <ErrorAlert error={save.error} />}

        <DialogFooter wrap="nowrap">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <DisabledReason reason={disabledReason}>
            <Button
              color="statusWarning"
              disabled={disabledReason !== null}
              loading={saving}
              data-dialog-primary
              onClick={() => {
                // ⛔ B149 (KIT §6.9): the button of a closed `Modal` changes nothing; and one request at a time.
                if (!opened || save.isPending || disabledReason !== null || offset === null) return;
                save.mutate(offset);
              }}
            >
              {t('projects.unarchive.confirm')}
            </Button>
          </DisabledReason>
        </DialogFooter>
      </Stack>
    </FormModal>
  );
}

import { useEffect, useState, type JSX } from 'react';
import { Alert, Button, Stack, Text, Textarea } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
// ⚠ Діалог сам вантажиться за `import()` (вкладка Lifecycle) — поле дати їде в його чанку, а не в чанку сторінки (D-132).
import { DateOnlyInput } from '@/shared/dates/DateInputWithStyles';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, DisabledReason, FormModal } from '@/shared/ui/FormModal';
import { showDone } from '@/shared/ui/notify';
import { projectsQuery } from '../allProjects';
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
  windowEndProblem,
  type WindowEndProblem,
} from './unarchiveApi';

/** Найдовша причина, яку приймає сервер (`ProjectUnarchiving.MaxReasonLength`). */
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
 * ✎ project-window (етап 7, порція 2, P8b, §10.5): діалог «Повернути з архіву» — наслідки (рішення власника #1: дані року
 * повертаються з архівного сховища вночі, архівна копія року видаляється, для всіх проєктів року), обов'язкова причина
 * й новий останній день вікна (≥ сьогодні + 7, пропозиція +30 — П9). Рік не переносився — сервер повертає одразу.
 *
 * ⚠ Відмову сервера показує банер діалогу (ключі `err.*.unarchive*` — сід P8a); глобальний тост її не дублює.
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

  // Поля — заново при КОЖНОМУ відкритті: причина попереднього разу не має лишатися.
  useEffect(() => {
    if (!opened) return;
    setReason('');
    setLastDay(suggested < (minDate ?? '') ? (minDate ?? '') : suggested);
    // Лише відкриття скидає поля: фонове перечитування проєкту не має стирати набране.
  }, [opened]);

  const save = useMutation({
    meta: { handled: true },
    mutationFn: (offsetDays: number) => unarchiveProject(project.id, { reason: reason.trim(), windowOffsetDays: offsetDays }),
    onSuccess: async (result) => {
      await Promise.all([
        // Префікс `['projects']`: перелік проєктів (стан, вікно) і стан нічного повернення цього проєкту.
        queryClient.invalidateQueries({ queryKey: projectsQuery.queryKey }),
        queryClient.invalidateQueries({ queryKey: ['periods', project.id] }),
        queryClient.invalidateQueries({ queryKey: archiveReadinessKey(project.id) }),
        // Сторінка документа бере стан проєкту зі своєї картки (PSS-19a).
        queryClient.invalidateQueries({ queryKey: ['document'] }),
      ]);
      showDone(
        result.state === 'PendingRestore'
          ? t('projects.unarchive.scheduled')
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
                // ⛔ B149 (KIT §6.9): кнопка закритого `Modal` нічого не міняє; і один запит за раз.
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

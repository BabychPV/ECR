import { useEffect, useState, type JSX } from 'react';
import { Alert, Badge, Button, Group, NumberInput, Paper, Select, Stack, Table, Text, Textarea, Title } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, DisabledReason, FormModal } from '@/shared/ui/FormModal';
import { showDone } from '@/shared/ui/notify';
import {
  getCalcSubjectSourceYears,
  listCalcSubjectSourceCandidates,
  removeCalcSubjectSourceYear,
  setCalcSubjectSourceYear,
  streamKeys,
  type CalcSubjectSourceYear,
  type CalcSubjectSourceYears,
} from './api';

/** Longest reason the server accepts (`err.ECR-REQ-0422.calcSubjectSourceYearReasonRequired`). */
const ReasonMaxLength = 400;

/** What the dialog edits: a new year (`year === null`) or the project of an existing entry. */
interface Editing {
  readonly year: number | null;
  readonly projectId: number | null;
}

function projectText(row: CalcSubjectSourceYear): string {
  return row.projectCode ?? t('extcalc.srcYears.hiddenProject');
}

/** Year for a new entry: the one after the last, or the current one when there are no entries. */
function suggestedYear(data: CalcSubjectSourceYears): number {
  const last = data.items.reduce((max, row) => Math.max(max, row.year), 0);
  return last === 0 ? new Date().getFullYear() : Math.min(last + 1, data.maxYear);
}

/**
 * ✎ project-window (after stage 4f): the «year → document source project» block in the calculation settings. A period run
 * takes `DOCVALUE` documents from the project of the period's year (`calc.CalcSubjectSourceProject`); a year without an entry is refused with
 * `ECR-CALC-4091`. Entries are visible here (`Calculation.View`) and, with stream-change rights (`canManage` from the response), are added,
 * replaced and removed. Each action is saved immediately — separately from the stream form's «Save» button.
 *
 * ⛔ The reason is REQUIRED for adding, replacing and removing (the same field as in returning a month to work): it goes to the journal,
 * without it the button is disabled (in the project dialog — with an explanation; in the delete confirmation — without a hint), and the server
 * refuses with `422`.
 *
 * ⛔ A year with approved months is immutable: buttons are disabled with an explanation, and the server refuses with `409` — its text is shown by the
 * dialog. Project choice offers only those the server will accept (`…/source-projects/{year}/candidates`): visible, not archived, of this year.
 */
export function SourceProjectYears({ subjectId, subjectName }: { readonly subjectId: number; readonly subjectName: string }): JSX.Element {
  const queryClient = useQueryClient();
  const years = useQuery({
    queryKey: streamKeys.sourceYears(subjectId),
    queryFn: () => getCalcSubjectSourceYears(subjectId),
  });
  const [editing, setEditing] = useState<Editing | null>(null);
  const [removing, setRemoving] = useState<CalcSubjectSourceYear | null>(null);
  // The row stays in the confirmation title while the dialog is closing.
  const [shownRemoving, setShownRemoving] = useState<CalcSubjectSourceYear | null>(null);
  const [removeReason, setRemoveReason] = useState('');

  const stored = (data: CalcSubjectSourceYears): void => {
    queryClient.setQueryData(streamKeys.sourceYears(subjectId), data);
  };

  const remove = useMutation({
    // The confirmation dialog shows the refusal — the global toast does not duplicate it.
    meta: { handled: true },
    mutationFn: (target: { readonly year: number; readonly reason: string }) =>
      removeCalcSubjectSourceYear(subjectId, target.year, target.reason),
    onSuccess: (data, target) => {
      stored(data);
      showDone(t('extcalc.srcYears.removed', { year: String(target.year) }));
      setRemoving(null);
    },
  });
  const removeLoading = usePendingLoading(remove.isPending);
  const removeReasonGiven = removeReason.trim().length > 0;

  const title = t('extcalc.srcYears.title');
  const canManage = years.data?.canManage === true;
  const add = canManage ? (
    <Button
      size="xs"
      variant="default"
      data-testid="extcalc-src-years-add"
      onClick={() => setEditing({ year: null, projectId: null })}
    >
      {t('extcalc.srcYears.add')}
    </Button>
  ) : undefined;

  return (
    <Paper component="section" withBorder p="md" aria-label={title} data-testid="extcalc-src-years">
      <Stack gap="sm">
        <div>
          <Title order={3} size="h5">
            {title}
          </Title>
          <Text size="sm" c="dimmed">
            {t('extcalc.srcYears.hint')}
          </Text>
        </div>

        <AsyncBoundary
          isPending={years.isPending}
          error={years.error}
          data={years.data}
          isEmpty={(data) => data.items.length === 0}
          emptyTitle={t('extcalc.srcYears.empty')}
          emptyHint={t('extcalc.srcYears.emptyHint')}
          emptyAction={add}
          skeleton="table"
          onRetry={() => void years.refetch()}
        >
          {(data) => (
            <Stack gap="sm">
              <Table withTableBorder captionSide="top" data-testid="extcalc-src-years-table">
                <Table.Caption>{t('extcalc.srcYears.caption')}</Table.Caption>
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th scope="col">{t('extcalc.srcYears.year')}</Table.Th>
                    <Table.Th scope="col">{t('extcalc.srcYears.project')}</Table.Th>
                    {data.canManage && <Table.Th scope="col">{t('extcalc.srcYears.actions')}</Table.Th>}
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {data.items.map((row) => {
                    const locked = row.approvedMonths > 0 ? t('extcalc.srcYears.lockedReason') : null;
                    return (
                      <Table.Tr key={row.year} data-year={row.year}>
                        <Table.Th scope="row">{row.year}</Table.Th>
                        <Table.Td>
                          <Group gap="xs">
                            {row.projectCode === null ? (
                              <Text size="sm" c="dimmed">
                                {projectText(row)}
                              </Text>
                            ) : (
                              <Text size="sm">{row.projectCode}</Text>
                            )}
                            {row.projectArchived && (
                              <Badge size="xs" color="statusWarning">
                                {t('extcalc.srcYears.archived')}
                              </Badge>
                            )}
                            {row.approvedMonths > 0 && (
                              <Text size="xs" c="dimmed">
                                {t('extcalc.srcYears.approvedMonths', { count: String(row.approvedMonths) })}
                              </Text>
                            )}
                          </Group>
                        </Table.Td>
                        {data.canManage && (
                          <Table.Td>
                            <Group gap="xs" wrap="nowrap">
                              <DisabledReason reason={locked}>
                                <Button
                                  size="xs"
                                  variant="default"
                                  disabled={locked !== null}
                                  aria-label={t('extcalc.srcYears.changeOf', { year: String(row.year) })}
                                  onClick={() => setEditing({ year: row.year, projectId: row.projectId })}
                                >
                                  {t('extcalc.srcYears.change')}
                                </Button>
                              </DisabledReason>
                              <DisabledReason reason={locked}>
                                <Button
                                  size="xs"
                                  variant="subtle"
                                  color="statusError"
                                  disabled={locked !== null}
                                  aria-label={t('extcalc.srcYears.removeOf', { year: String(row.year) })}
                                  onClick={() => {
                                    remove.reset();
                                    // The reason is clean on EVERY open.
                                    setRemoveReason('');
                                    setShownRemoving(row);
                                    setRemoving(row);
                                  }}
                                >
                                  {t('extcalc.srcYears.remove')}
                                </Button>
                              </DisabledReason>
                            </Group>
                          </Table.Td>
                        )}
                      </Table.Tr>
                    );
                  })}
                </Table.Tbody>
              </Table>
              {add !== undefined && <Group>{add}</Group>}
            </Stack>
          )}
        </AsyncBoundary>

        {years.data !== undefined && !years.data.canManage && (
          <Text size="xs" c="dimmed" data-testid="extcalc-src-years-readonly">
            {t('extcalc.srcYears.noRight')}
          </Text>
        )}
      </Stack>

      {years.data !== undefined && (
        <SourceYearDialog
          subjectId={subjectId}
          subjectName={subjectName}
          years={years.data}
          editing={editing}
          onClose={() => setEditing(null)}
          onSaved={stored}
        />
      )}

      <ConfirmModal
        opened={removing !== null}
        title={t('extcalc.srcYears.removeTitle', {
          year: shownRemoving === null ? '' : String(shownRemoving.year),
          project: shownRemoving === null ? '' : projectText(shownRemoving),
        })}
        text={t('extcalc.srcYears.removeText', { year: shownRemoving === null ? '' : String(shownRemoving.year), name: subjectName })}
        verb={t('extcalc.srcYears.removeVerb')}
        isPending={removeLoading}
        confirmDisabled={!removeReasonGiven}
        onClose={() => setRemoving(null)}
        onConfirm={() => {
          // ⛔ B149 (KIT §6.9): the button of a closed dialog returns nothing; and one request at a time.
          if (removing === null || remove.isPending || !removeReasonGiven) return;
          remove.mutate({ year: removing.year, reason: removeReason.trim() });
        }}
      >
        <Stack gap="sm">
          {/* ✎ 15.12: after removal a year run is refused (ECR-CALC-4091) until a new entry is added. */}
          <Alert color="statusWarning" variant="light" data-testid="extcalc-src-year-remove-refused">
            {t('extcalc.srcYears.removeRefused', { year: shownRemoving === null ? '' : String(shownRemoving.year) })}
          </Alert>
          <Textarea
            required
            label={t('extcalc.srcYears.reason')}
            description={t('extcalc.srcYears.reasonHint')}
            value={removeReason}
            onChange={(event) => setRemoveReason(event.currentTarget.value)}
            maxLength={ReasonMaxLength}
            minRows={2}
            autosize
            data-testid="extcalc-src-year-remove-reason"
          />
          {remove.error !== null && <ErrorAlert error={remove.error} />}
        </Stack>
      </ConfirmModal>
    </Paper>
  );
}

function SourceYearDialog({
  subjectId,
  subjectName,
  years,
  editing,
  onClose,
  onSaved,
}: {
  readonly subjectId: number;
  readonly subjectName: string;
  readonly years: CalcSubjectSourceYears;
  /** `null` — the dialog is closed. */
  readonly editing: Editing | null;
  readonly onClose: () => void;
  readonly onSaved: (data: CalcSubjectSourceYears) => void;
}): JSX.Element {
  const opened = editing !== null;
  // Mode and year stay in the title while the dialog is closing.
  const [fixedYear, setFixedYear] = useState<number | null>(null);
  const [initialProject, setInitialProject] = useState<number | null>(null);
  const [year, setYear] = useState<number | null>(null);
  const [projectId, setProjectId] = useState<number | null>(null);
  const [reason, setReason] = useState('');

  const save = useMutation({
    // The dialog banner shows the refusal — the global toast does not duplicate it.
    meta: { handled: true },
    mutationFn: (target: { readonly year: number; readonly projectId: number; readonly reason: string }) =>
      setCalcSubjectSourceYear(subjectId, target.year, target.projectId, target.reason),
    onSuccess: (data, target) => {
      onSaved(data);
      const saved = data.items.find((row) => row.year === target.year);
      showDone(t('extcalc.srcYears.saved', { year: String(target.year), project: saved === undefined ? '' : projectText(saved) }));
      onClose();
    },
  });
  const saving = usePendingLoading(save.isPending);

  // Fields and the previous refusal are clean on EVERY open.
  useEffect(() => {
    if (editing === null) return;
    setFixedYear(editing.year);
    setInitialProject(editing.projectId);
    setYear(editing.year ?? suggestedYear(years));
    setProjectId(editing.projectId);
    setReason('');
    save.reset();
    // Only opening resets the fields.
  }, [editing]);

  const adding = fixedYear === null;
  const yearValid = year !== null && Number.isInteger(year) && year >= years.minYear && year <= years.maxYear;
  const yearTaken = adding && yearValid && years.items.some((row) => row.year === year);
  const yearError =
    year !== null && !yearValid
      ? t('extcalc.srcYears.yearNeeded', { min: String(years.minYear), max: String(years.maxYear) })
      : yearTaken
        ? t('extcalc.srcYears.yearTaken', { year: String(year) })
        : undefined;

  const candidates = useQuery({
    queryKey: streamKeys.sourceCandidates(subjectId, year ?? 0),
    queryFn: () => listCalcSubjectSourceCandidates(subjectId, year ?? 0),
    enabled: opened && yearValid && !yearTaken,
  });
  const options = (candidates.data ?? []).map((p) => ({ value: String(p.projectId), label: p.projectCode }));
  const chosen = projectId !== null && options.some((o) => o.value === String(projectId)) ? String(projectId) : null;

  const disabledReason = !yearValid
    ? t('extcalc.srcYears.yearNeeded', { min: String(years.minYear), max: String(years.maxYear) })
    : yearTaken
      ? t('extcalc.srcYears.yearTaken', { year: String(year) })
      : chosen === null
        ? t('extcalc.srcYears.projectNeeded')
        : !adding && Number(chosen) === initialProject
          ? t('extcalc.srcYears.sameProject')
          : reason.trim().length === 0
            ? t('extcalc.srcYears.reasonNeeded')
            : null;

  return (
    <FormModal
      opened={opened}
      onClose={onClose}
      title={
        adding
          ? t('extcalc.srcYears.addTitle', { name: subjectName })
          : t('extcalc.srcYears.changeTitle', { year: String(fixedYear), name: subjectName })
      }
      dirty={(adding ? projectId !== null : projectId !== initialProject) || reason.trim().length > 0}
    >
      <Stack gap="sm" data-testid="extcalc-src-year-dialog">
        {adding && (
          <NumberInput
            required
            label={t('extcalc.srcYears.year')}
            value={year ?? ''}
            min={years.minYear}
            max={years.maxYear}
            allowDecimal={false}
            allowNegative={false}
            clampBehavior="none"
            error={yearError}
            onChange={(value) => {
              setYear(typeof value === 'number' ? value : null);
              setProjectId(null);
            }}
            data-autofocus
          />
        )}
        <Select
          required
          searchable
          label={t('extcalc.srcYears.project')}
          description={t('extcalc.srcYears.projectHint')}
          data={options}
          value={chosen}
          disabled={!yearValid || yearTaken || candidates.isPending}
          nothingFoundMessage={t('extcalc.srcYears.noProjects')}
          onChange={(value) => setProjectId(value === null ? null : Number(value))}
        />
        {candidates.error !== null && <ErrorAlert error={candidates.error} onRetry={() => void candidates.refetch()} />}
        {candidates.data !== undefined && candidates.data.length === 0 && (
          <Text size="sm" c="dimmed" data-testid="extcalc-src-year-no-projects">
            {t('extcalc.srcYears.noProjects')}
          </Text>
        )}
        <Textarea
          required
          label={t('extcalc.srcYears.reason')}
          description={t('extcalc.srcYears.reasonHint')}
          value={reason}
          onChange={(event) => setReason(event.currentTarget.value)}
          maxLength={ReasonMaxLength}
          minRows={2}
          autosize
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
              data-testid="extcalc-src-year-save"
              onClick={() => {
                // ⛔ B149 (KIT §6.9): the button of a closed `Modal` returns nothing; and one request at a time.
                if (!opened || save.isPending || disabledReason !== null || year === null || chosen === null) return;
                save.mutate({ year, projectId: Number(chosen), reason: reason.trim() });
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

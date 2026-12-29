import { useEffect, useRef, useState, type JSX } from 'react';
import { useReturnFocusOnUnmount } from '@/shared/a11y/focusHooks';
import { Alert, Anchor, Button, Group, Modal, Progress, Radio, SegmentedControl, Select, Stack, Table, Text, TextInput } from '@mantine/core';
import { useMutation, useQuery } from '@tanstack/react-query';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { statusKey } from '@/shared/ui/StatusBadge';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { useProjectPeriodName } from '@/features/projects/projectPeriodName';
import { periodRanges } from './periodRanges';
import { t } from '@/shared/i18n';
import { rowKeyText } from '@/features/grid/rowKeyText';
import { useSettledAction } from '@/features/grid/settleEdits';
import { JobErrorDetails } from '@/features/jobs/JobErrorDetails';
import { isActiveJob } from '@/features/jobs/myTasks';
import { useJobStatus } from '@/features/jobs/useJobStatus';
import { migrationChangeText } from './migrationChangeText';
import {
  BackupConfirmationThreshold,
  getVersionMigrationTargets,
  migrateDocumentVersion,
  startMigrateDocumentVersion,
  type VersionMigrationMode,
  type VersionMigrationRangeChoice,
  type VersionMigrationReport,
} from './versionMigrationApi';

/** How many differences to show in the dialog; the rest — as a counter. */
const ShownItems = 50;

/** Kind of a report line: the calculation bindings of the column differ between the versions. */
const BindingsDiffer = 'BindingsDiffer';

/** Kind of a report line: a column with typed numbers that the next load of a source may replace. */
const TypedNotRecognised = 'TypedNotRecognised';

/**
 * Label of the refusal reason. Keys are LITERALS, not string assembly: the catalog
 * guard looks for literals in the client, and an assembled key would slip past.
 */
export function refusalText(reason: string): string {
  switch (reason) {
    case 'structural':
      return t('documents.migrateRefusalStructural');
    case 'dataLoss':
      return t('documents.migrateRefusalDataLoss');
    case 'guardedWithData':
      return t('documents.migrateRefusalGuarded');
    case 'sheetsLocked':
      return t('documents.migrateRefusalSheetsLocked');
    // A shared value of a year template: the month would show another value without anything written into it.
    case 'lockedMonthsChange':
      return t('documents.migrateRefusalLockedMonths');
    // The header belongs to every month: an approved one keeps its registry entry.
    case 'headerEntryApproved':
      return t('documents.migrateRefusalHeaderApproved');
    // ✎ V-7: manual values (D-461) on submitted/approved sheets that the target does not allow.
    case 'lockedOverridesLost':
      return t('documents.migrateRefusalLockedOverrides');
    case 'projectArchived':
      return t('documents.migrateRefusalArchived');
    case 'grantsNotMapped':
      return t('documents.migrateRefusalGrantsNotMapped');
    case 'bindingsNotMapped':
      return t('documents.migrateRefusalBindingsNotMapped');
    case 'methodologyKeysNotMapped':
      return t('documents.migrateRefusalMethodologyKeysNotMapped');
    case 'mappingsNotMapped':
      return t('documents.migrateRefusalMappingsNotMapped');
    case 'sheetCopiesNotMapped':
      return t('documents.migrateRefusalSheetCopiesNotMapped');
    case 'assignmentsConflict':
      return t('documents.migrateRefusalAssignmentsConflict');
    // ✎ LAND-YEAR L3 (B-static): the year anchor is empty, the year months disagree in a non-monthly cell.
    case 'nonMonthConflict':
      return t('documents.migrateRefusalNonMonthConflict');
    // months-by-data: both columns are named by an item of the report.
    case 'monthLinkConflict':
      return t('documents.migrateRefusalMonthLinkConflict');
    default:
      return reason;
  }
}

/** Label of the kind of difference; keys are literals (see {@link refusalText}). */
export function itemKindText(kind: string): string {
  switch (kind) {
    case 'Added':
      return t('documents.migrateKindAdded');
    case 'Removed':
      return t('documents.migrateKindRemoved');
    case 'Lost':
      return t('documents.migrateKindLost');
    case 'Modified':
      return t('documents.migrateKindModified');
    case 'Presentation':
      return t('documents.migrateKindPresentation');
    // The numbers stay as they are, only their unit is now named.
    case 'UnitRelabeled':
      return t('documents.migrateKindUnitRelabeled');
    // F82: a note without a count; the old version only warned about such numbers.
    case 'UnitLimitsEnforced':
      return t('documents.migrateKindUnitLimitsEnforced');
    // ✎ D-461: a manual value instead of a formula will not move over as manual — the cell is again calculated by the formula of the target version.
    case 'OverrideLost':
      return t('documents.migrateKindOverrideLost');
    // Point 61: the new version has no formula for a calculated column; the new value names the months.
    case 'NumberWithoutFormula':
      return t('documents.migrateKindNumberWithoutFormula');
    // The same in submitted, approved and closed months: the number goes when such a month is open again and calculated.
    case 'NumberKeptWithoutFormula':
      return t('documents.migrateKindNumberKeptWithoutFormula');
    // Point 61: the year sheet shows such a column from the first month only; the new value names the months.
    case 'TypedNotOnYearSheet':
      return t('documents.migrateKindTypedNotOnYearSheet');
    // fx-binding-change-marks-months: the numbers of a submitted or approved sheet would come from other bindings.
    case BindingsDiffer:
      return t('documents.migrateKindBindingsDiffer');
    // F183: the number of values is the number of cells with a number of a person.
    case 'TypedNotRecognised':
      return t('documents.migrateKindTypedNotRecognised');
    // F342: the path names the cell and its PI source; for a removed column the number of values is the number of its cells.
    case 'PiSourceRemoved':
      return t('documents.migrateKindPiSourceRemoved');
    case 'PiSourceTaken':
      return t('documents.migrateKindPiSourceTaken');
    case 'PiSourceNotFitting':
      return t('documents.migrateKindPiSourceNotFitting');
    case 'PiSourceSharedVersion':
      return t('documents.migrateKindPiSourceSharedVersion');
    // An empty cell shows the default value of its column or row, in an approved month too.
    case 'DefaultValue':
      return t('documents.migrateKindDefaultValue');
    // The number of values of such an item is the number of submitted or approved months that would show another value.
    case 'LockedMonthValue':
      return t('documents.migrateKindLockedMonthValue');
    // Reported only: empty rows (the number of values is the number of rows) and totals of the year; the new value names the months.
    case 'LockedMonthRowsAppear':
      return t('documents.migrateKindLockedMonthRowsAppear');
    case 'LockedMonthRowsDisappear':
      return t('documents.migrateKindLockedMonthRowsDisappear');
    case 'YearTotalFormula':
      return t('documents.migrateKindYearTotalFormula');
    // A note: the approved months stay without the new column.
    case 'ColumnAfterApproval':
      return t('documents.migrateKindColumnAfterApproval');
    // months-by-data: a note, it stops nobody.
    case 'TakenByCode':
      return t('documents.migrateKindTakenByCode');
    case 'MonthLinkConflict':
      return t('documents.migrateKindMonthLinkConflict');
    default:
      return kind;
  }
}

export interface VersionMigrationDialogProps {
  readonly documentId: number;

  /** Close the dialog (cancellation or a successful move). */
  readonly onClose: () => void;

  /** Background move task held by the page; `null` - no move. */
  readonly jobId: string | null;

  /** The page remembers (or forgets, `null`) the move task, and whether its report named typed numbers the next load may replace. */
  readonly onJobChange: (jobId: string | null, typedAtRisk?: boolean) => void;
}

/**
 * "Move to the new template version" (FR-7.5): an explicit operation with a preliminary
 * preview of the consequences.
 *
 * ⛔ The move button is available ONLY after a dry run for the SAME pair
 * "version × mode", and only if the report says "can". Any change of the selection
 * resets the report: the person must confirm what they saw, not the previous
 * selection. The server recalculates the plan anyway under the project lock — the client
 * condition only prevents pressing at random.
 *
 * ⚠ The template version lives on the project, so all project documents are moved —
 * the report says how many, and the dialog shows it in the first line.
 *
 * ⚠ The dialog is mounted anew on every opening (see `VersionMigrationAction.tsx`),
 * so the selection and the report start from zero each time without a separate reset.
 */
export function VersionMigrationDialog({
  documentId,
  onClose,
  jobId,
  onJobChange,
}: VersionMigrationDialogProps): JSX.Element {
  useReturnFocusOnUnmount();

  const [targetId, setTargetId] = useState<string | null>(null);
  const [mode, setMode] = useState<VersionMigrationMode>('Safe');
  // AN-39/L8-09: the report carries the selection key for which it was received; shown only on a match.
  const [reportState, setReportState] = useState<{ key: string; result: VersionMigrationReport } | null>(null);
  // RPT-STABLE Part B: "the whole project" / "from month X". A change of scope or X invalidates the report, like version and mode.
  const [range, setRange] = useState<VersionMigrationRangeChoice>('WholeProject');
  const [fromPeriod, setFromPeriod] = useState<number | null>(null);
  const fromMonth = range === 'FromMonth';
  const selectionKey = `${targetId ?? ''}|${mode}|${range}|${fromMonth ? String(fromPeriod ?? '') : ''}`;
  const report = reportState !== null && reportState.key === selectionKey ? reportState.result : null;
  // ACC-OW: the person declined the overwrite for this selection (reset together with the report).
  const [overwriteDeclined, setOverwriteDeclined] = useState(false);
  const overwriteAccepted = report?.guardedOverwriteAccepted === true;
  // KI-2: above the value threshold the server requires a backup confirmation (otherwise 422/Failed migrateBackupRequired).
  const [backupConfirmation, setBackupConfirmation] = useState('');
  const [backupTouched, setBackupTouched] = useState(false);
  const backupRequired = report !== null && report.transferredValues >= BackupConfirmationThreshold;
  const backupMissing = backupRequired && backupConfirmation.trim() === '';
  const backupRef = useRef<HTMLInputElement>(null);
  // CL-13: "Yes"/"No" unmount the offer together with the focused button - focus fell onto `body`.
  // Where to give it is decided AFTER the answer: "No" → "Dry run", "Yes" → "Move".
  const dryRunButtonRef = useRef<HTMLButtonElement>(null);
  const applyButtonRef = useRef<HTMLButtonElement>(null);
  const focusAfterOffer = useRef<'dryRun' | 'apply' | null>(null);

  // The field appears after the dry run - focus on it, so that the new required field is not left unnoticed.
  useEffect(() => {
    if (backupRequired) {
      backupRef.current?.focus();
    }
  }, [backupRequired]);

  const targets = useQuery({
    queryKey: ['document', documentId, 'migrate-version-targets'],
    queryFn: () => getVersionMigrationTargets(documentId),
  });

  // AN-39/L8-14: the refusal is shown by ErrorAlert in the dialog (`dryRun.error`/`apply.error`) -
  // without `handled` the global net added a second toast.
  const dryRun = useMutation({
    meta: { handled: true },
    mutationFn: (args: { key: string; accept: boolean }) =>
      migrateDocumentVersion({
        documentId,
        targetVersionId: Number(targetId),
        mode,
        dryRun: true,
        acceptGuardedOverwrite: args.accept,
        range,
        fromPeriodKey: fromPeriod,
      }).then((result) => ({ key: args.key, result })),
    onSuccess: (done) => setReportState(done),
  });

  // D-2 RC15B: the move runs as a BACKGROUND task - POST gives `jobId`, held by the PAGE (`jobId`/`onJobChange`):
  // completion (cache invalidation, toast) is also on the page (`useMigrationJobCompletion`) and survives closing the
  // dialog. Here - only showing the state and progress of the same task (the `['job', id]` query is shared).
  const apply = useMutation({
    meta: { handled: true },
    mutationFn: (args: { accept: boolean; backup: string }) =>
      startMigrateDocumentVersion({
        documentId,
        targetVersionId: Number(targetId),
        mode,
        acceptGuardedOverwrite: args.accept,
        backupConfirmation: args.backup,
        range,
        fromPeriodKey: fromPeriod,
      }),
    onSuccess: (accepted) => onJobChange(accepted.jobId, report !== null && namesTypedNumbers(report)),
  });

  const job = useJobStatus(jobId);
  const jobState = job.data?.state ?? null;
  // The task is queued but the state has not arrived yet, - also "running": the button must not flash active.
  const jobRunning = jobId !== null && job.error === null && (jobState === null || isActiveJob(jobState));
  const jobFailed = jobState === 'Failed' || jobState === 'Cancelled';
  const jobMessage = job.data?.message ?? null;

  const { reset: resetApply } = apply;

  // Any change of the selection invalidates the report - see the component comment. This change does NOT reset the task: the dialog
  // is also mounted when opened over a still-running task, and a reset on mount would lose it.
  useEffect(() => {
    setReportState(null);
    setOverwriteDeclined(false);
    setBackupTouched(false);
    // The copy confirmation belongs to exactly this "version × mode" selection: do not carry it over to another.
    setBackupConfirmation('');
    resetApply();
  }, [targetId, mode, range, fromPeriod, resetApply]);

  const options = (targets.data?.targets ?? []).map((v) => ({ value: String(v.id), label: v.version }));
  // AN-28 P2-2: busy also for the time of saving what was typed before Apply.
  const settled = useSettledAction(apply.isPending);
  const busy = dryRun.isPending || apply.isPending || settled.settling || jobRunning;

  useEffect(() => {
    const want = focusAfterOffer.current;
    if (want === null || busy) return;
    focusAfterOffer.current = null;
    // The new required field of the copy takes focus itself (effect above) - do not take it away.
    if (backupMissing) return;
    if (want === 'apply' && report?.canApply === true) applyButtonRef.current?.focus();
    else dryRunButtonRef.current?.focus();
  }, [busy, report, overwriteDeclined, backupMissing]);

  return (
    <Modal opened onClose={onClose} title={t('documents.migrateVersionTitle')} size="lg">
      <Stack gap="sm">
        {targets.data !== undefined && (
          <Text size="sm" data-migrate-current="">
            {t('documents.migrateCurrentVersion', { version: targets.data.currentVersion })}
          </Text>
        )}

        {targets.error !== null && <ErrorAlert error={targets.error} />}

        {targets.data !== undefined && options.length === 0 && (
          <Text size="sm" c="dimmed" data-migrate-no-targets="">
            {t('documents.migrateNoTargets')}
          </Text>
        )}

        <Select
          label={t('documents.migrateTarget')}
          data={options}
          value={targetId}
          onChange={(value) => {
            setTargetId(value);
            onJobChange(null);
          }}
          disabled={options.length === 0 || busy}
          data-testid="migrate-target"
        />

        <SegmentedControl
          aria-label={t('documents.migrateVersionTitle')}
          value={mode}
          onChange={(value) => {
            setMode(value as VersionMigrationMode);
            onJobChange(null);
          }}
          disabled={busy}
          data={[
            { value: 'Safe', label: t('documents.migrateModeSafe') },
            { value: 'Presentation', label: t('documents.migrateModePresentation') },
          ]}
          data-testid="migrate-mode"
        />
        <Text size="xs" c="dimmed">
          {mode === 'Safe' ? t('documents.migrateModeSafeHint') : t('documents.migrateModePresentationHint')}
        </Text>

        {targets.data?.fromMonthEnabled === true && (
          <Stack gap="xs" data-migrate-range-block="">
            <Radio.Group
              label={t('documents.migrateRangeLabel')}
              value={range}
              onChange={(value) => {
                setRange(value as VersionMigrationRangeChoice);
                onJobChange(null);
              }}
              data-testid="migrate-range"
            >
              <Group gap="md" mt="xs">
                <Radio value="WholeProject" label={t('documents.migrateRangeWhole')} disabled={busy} />
                <Radio value="FromMonth" label={t('documents.migrateRangeFromMonth')} disabled={busy} />
              </Group>
            </Radio.Group>
            {fromMonth && (
              <>
                <PeriodPicker
                  label={t('documents.migrateFromMonthLabel')}
                  value={fromPeriod}
                  onChange={(value) => {
                    setFromPeriod(value);
                    onJobChange(null);
                  }}
                  disabled={busy}
                />
                <Text size="xs" c="dimmed">
                  {t('documents.migrateFromMonthHint')}
                </Text>
              </>
            )}
          </Stack>
        )}

        {dryRun.error !== null && <ErrorAlert error={dryRun.error} />}

        {report !== null && <MigrationReport report={report} />}

        {report !== null && isOverwriteOffer(report) && !overwriteDeclined && (
          <OverwriteOffer
            report={report}
            busy={busy}
            onYes={() => {
              focusAfterOffer.current = 'apply';
              dryRun.mutate({ key: selectionKey, accept: true });
            }}
            onNo={() => {
              focusAfterOffer.current = 'dryRun';
              setOverwriteDeclined(true);
            }}
          />
        )}

        {overwriteAccepted && report !== null && report.canApply && (
          <Alert color="statusWarning" data-migrate-overwrite-accepted="">
            {t('documents.migrateGuardedOverwriteAccepted', { count: report.guardedOverwritable ?? 0 })}
          </Alert>
        )}

        {report !== null && backupRequired && (
          <TextInput
            label={t('documents.migrateBackupLabel')}
            description={t('documents.migrateBackupHint', {
              count: report.transferredValues,
              threshold: BackupConfirmationThreshold,
            })}
            ref={backupRef}
            value={backupConfirmation}
            onChange={(event) => setBackupConfirmation(event.currentTarget.value)}
            onBlur={() => setBackupTouched(true)}
            error={backupMissing && backupTouched ? t('documents.migrateBackupMissing') : null}
            required
            maxLength={500}
            disabled={busy}
            data-testid="migrate-backup-confirmation"
          />
        )}

        {apply.error !== null && <ErrorAlert error={apply.error} />}

        {job.error !== null && <ErrorAlert error={job.error} />}

        {jobRunning && (
          <Stack gap="xs" data-migrate-progress="">
            <Progress color="var(--ecr-accent)" value={job.data?.percent ?? 0} aria-label={t('documents.migrateVersionTitle')} />
            <Text size="sm">{t('documents.migrateRunning', { percent: job.data?.percent ?? 0 })}</Text>
            {jobMessage !== null && (
              <Text size="xs" c="dimmed">
                {jobMessage}
              </Text>
            )}
          </Stack>
        )}

        {jobFailed && (
          <Alert color="statusError" data-migrate-job-failed="">
            {t('documents.migrateJobFailed', { reason: job.data?.error ?? '' })}
            {job.data !== undefined && <JobErrorDetails status={job.data} />}
          </Alert>
        )}

        <Group justify="flex-end" mt="xs">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <Button
            ref={dryRunButtonRef}
            variant="default"
            disabled={targetId === null || (fromMonth && fromPeriod === null) || busy}
            loading={dryRun.isPending}
            onClick={() => {
              // "No" is not sticky: a new dry run offers the overwrite again.
              setOverwriteDeclined(false);
              dryRun.mutate({ key: selectionKey, accept: false });
            }}
            data-testid="migrate-dry-run"
          >
            {t('documents.migrateDryRun')}
          </Button>
          <Button
            ref={applyButtonRef}
            disabled={report === null || !report.canApply || backupMissing || busy}
            loading={apply.isPending || settled.settling || jobRunning}
            onClick={() => {
              // ⛔ B149 (KIT §6.9): after `Succeeded` the page still re-reads ALL queries and only then closes the dialog —
              // the task is no longer "running", the "can" report is in place, and a click started a second move. A new attempt — only after
              // the task is refused or the selection changes (both reset `jobId`).
              if (jobState === 'Succeeded' || busy) return;
              settled.run(() => apply.mutateAsync({ accept: overwriteAccepted, backup: backupRequired ? backupConfirmation : '' }));
            }}
            data-testid="migrate-apply"
          >
            {t('documents.migrateApply')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}

/**
 * ACC-OW: the report is refused ONLY through `guardedWithData`, and all such values are under the new cell formula
 * (`guardedOverwritable === guardedValues`): then the person is offered an overwrite. Another reason or values outside the
 * formula (narrowing, type, unit...) - the flag will not remove them, no offer.
 */
export function isOverwriteOffer(report: VersionMigrationReport): boolean {
  const overwritable = report.guardedOverwritable ?? 0;

  return (
    !report.canApply
    && report.guardedOverwriteAccepted !== true
    && report.refusals.length === 1
    && report.refusals[0] === 'guardedWithData'
    && overwritable > 0
    && overwritable === report.guardedValues
  );
}

/** F183: the report names columns with typed numbers the next load may replace. */
function namesTypedNumbers(report: VersionMigrationReport): boolean {
  return (report.warnings ?? []).some((w) => w.code === 'typedNumbersNotRecognised');
}

type LockedItem = NonNullable<VersionMigrationReport['lockedSheetItems']>[number];

interface OverwriteOfferProps {
  readonly report: VersionMigrationReport;
  readonly busy: boolean;
  readonly onYes: () => void;
  readonly onNo: () => void;
}

/** Overwrite confirmation: the list of cells (without values) and "Yes/No". */
function OverwriteOffer({ report, busy, onYes, onNo }: OverwriteOfferProps): JSX.Element {
  const items = report.guardedOverwrittenItems ?? [];
  const noRef = useRef<HTMLButtonElement>(null);

  // A safe action ("No") - in focus when the offer appears: Enter will not accidentally overwrite data.
  useEffect(() => {
    noRef.current?.focus();
  }, []);

  return (
    // `role="alert"` - the screen reader announces the offer appearing (it appears after an action, not on opening).
    <Alert color="statusWarning" role="alert" data-migrate-overwrite-offer="">
      <Stack gap="xs">
        <Text size="sm" fw={500}>
          {t('documents.migrateGuardedOverwriteTitle', { count: report.guardedOverwritable ?? 0 })}
        </Text>
        <Text size="sm">{t('documents.migrateGuardedOverwriteBody')}</Text>
        {items.length > 0 && (
          <Stack gap="xs" data-migrate-overwrite-items="">
            {items.map((item) => (
              <Text size="xs" key={`${item.sheetCode}|${item.tableCode}|${item.rowKey}|${item.columnCode}`}>
                {t('documents.migrateGuardedOverwriteItem', {
                  sheet: item.sheetCode,
                  table: item.tableCode,
                  row: rowKeyText(item.rowKey),
                  column: item.columnCode,
                  values: item.values,
                })}
              </Text>
            ))}
          </Stack>
        )}
        {report.guardedOverwrittenItemsTruncated === true && (
          <Text size="xs" c="dimmed" data-migrate-overwrite-more="">
            {t('documents.migrateGuardedOverwriteMore')}
          </Text>
        )}
        <Group justify="flex-end">
          <Button ref={noRef} variant="default" size="xs" disabled={busy} onClick={onNo} data-testid="migrate-overwrite-no">
            {t('documents.migrateGuardedOverwriteCancel')}
          </Button>
          <Button size="xs" color="statusWarning" disabled={busy} onClick={onYes} data-testid="migrate-overwrite-yes">
            {t('documents.migrateGuardedOverwriteConfirm')}
          </Button>
        </Group>
      </Stack>
    </Alert>
  );
}

/** One submitted or approved sheet of a month, with the words of the page for the month and the state. */
function lockedItemText(item: LockedItem, name: (periodKey: number) => string): string {
  return t('documents.migrateLockedItem', {
    sheet: item.sheetCode,
    period: name(item.periodKey),
    status: t(statusKey('sheet', item.status)),
  });
}

/** A list of sheets that is a part says how many more there are and how to see them. */
function MoreSheets({ total, shown, unseen, of }: {
  readonly total: number;
  readonly shown: number;
  readonly unseen: boolean;
  readonly of: 'locked' | 'overrides';
}): JSX.Element | null {
  if (total <= shown) return null;

  return (
    <Text size="xs" c="dimmed" role="note" data-migrate-more={of}>
      {unseen
        ? t('documents.migrateMoreLockedSheets', { count: total - shown })
        : t('documents.migrateMoreSheets', { count: total - shown })}
    </Text>
  );
}

/** F268: the approved months that will say "out of date" after the move. Their numbers stay, so this is told and hinders nothing. */
function ApprovedMarks({ report, name }: {
  readonly report: VersionMigrationReport;
  readonly name: (periodKey: number) => string;
}): JSX.Element | null {
  const total = report.approvedMarkMonths ?? 0;
  if (total === 0) return null;

  const shown = (report.approvedMarks ?? []).slice(0, ShownItems);
  const rest = total - shown.reduce((sum, item) => sum + item.periodKeys.length, 0);

  return (
    <Alert color="statusWarning" data-migrate-approved-marks="">
      <Stack gap="xs">
        <Text size="sm">{t('documents.migrateApprovedMarks')}</Text>
        {shown.map((item) => (
          // A new tab: the report of the check stays open.
          <Anchor
            size="xs"
            key={`${String(item.documentId)}|${item.sheetCode}`}
            href={`/documents/${String(item.documentId)}?periodKey=${String(item.periodKeys[0])}`}
            target="_blank"
            rel="noreferrer"
          >
            {t('documents.migrateApprovedMarkItem', { document: item.documentId, sheet: item.sheetCode, periods: periodRanges(item.periodKeys, name) })}
          </Anchor>
        ))}
        {rest > 0 && (
          <Text size="xs" c="dimmed" role="note" data-migrate-more="marks">
            {t('documents.migrateMoreApprovedMarks', { count: rest })}
          </Text>
        )}
      </Stack>
    </Alert>
  );
}

/** Dry run report: how many documents, what will move, what will hinder. */
function MigrationReport({ report }: { readonly report: VersionMigrationReport }): JSX.Element {
  const periodName = useProjectPeriodName();
  const name = (periodKey: number): string => periodName(periodKey, report);
  // The warning about typed numbers sends the person to this list, so their columns are in it also when others come first.
  const typed = report.items.slice(ShownItems).filter((item) => item.kind === TypedNotRecognised).slice(0, ShownItems);
  // F342: so does the one about lost PI sources.
  const piLost = report.items.slice(ShownItems).filter((item) => item.kind.startsWith('PiSource')).slice(0, ShownItems);
  const shown = [...report.items.slice(0, ShownItems), ...piLost, ...typed];
  const hidden = report.items.length - shown.length;
  const affected = (report.lockedSheetItems ?? []).filter((item) => item.affected).slice(0, ShownItems);
  const overridden = (report.lockedOverrideItems ?? []).slice(0, ShownItems);
  // Sheets this person does not see: returning the listed ones does not bring them into the list.
  const unseen = (report.warnings ?? []).some((warning) => warning.code === 'moreLockedSheets');

  return (
    <Stack gap="xs" data-migrate-report="">
      <Text size="sm" fw={500}>
        {t('documents.migrateDocuments', { count: report.documentCount })}
      </Text>
      <Text size="sm">
        {t('documents.migrateCounts', {
          transferred: report.transferredValues,
          lost: report.lostValues,
          guarded: report.guardedValues,
        })}
      </Text>

      {report.range === 'FromMonth' && report.effectiveFromPeriodKey != null && (
        <Text size="sm" data-migrate-effective={String(report.effectiveFromPeriodKey)}>
          {t('documents.migrateEffectiveFrom', { period: name(report.effectiveFromPeriodKey) })}
        </Text>
      )}

      {(report.warnings ?? []).some((w) => w.code === 'effectiveFromShiftedToJanuary') && (
        // Q-17 "year family": the requested X does not match the real start - the person must see it BEFORE applying.
        <Alert color="statusWarning" data-migrate-warn-january="">
          {t('documents.migrateWarnEffectiveFromJanuary', {
            requested: report.fromPeriodKey != null ? name(report.fromPeriodKey) : '',
            effective: report.effectiveFromPeriodKey != null ? name(report.effectiveFromPeriodKey) : '',
          })}
        </Alert>
      )}

      {(report.warnings ?? []).some((w) => w.code === 'headerFieldsLostForAllPeriods') && (
        // B2 L2 (3b): a header field removed in the new version loses its value for ALL periods - visible BEFORE applying.
        <Alert color="statusWarning" data-migrate-warn-header-lost="">
          {t('documents.migrateWarnHeaderFieldsLost')}
        </Alert>
      )}

      {namesTypedNumbers(report) && (
        // F183: after the move a load of a source may replace numbers a person typed - the list names the columns by their kind.
        <Alert color="statusWarning" data-migrate-warn-typed="">
          {t('documents.migrateWarnTypedNotRecognised')}
        </Alert>
      )}

      {(report.warnings ?? []).some((w) => w.code === 'piSourcesLost') && (
        <Alert color="statusWarning" data-migrate-warn-pi-sources="">
          {t('documents.migrateWarnPiSourcesLost')}
        </Alert>
      )}

      {(report.warnings ?? []).some((w) => w.code === 'moreDifferences') && (
        // The list of the differing months has only the cells this person sees: say that there are more and who can look.
        <Alert color="statusWarning" data-migrate-warn-more-differences="">
          {t('documents.migrateWarnMoreDifferences')}
        </Alert>
      )}

      {(report.warnings ?? []).some((w) => w.code === 'moreLockedSheets') && (
        // The lists of submitted and approved sheets have only the months this person sees: say that there are more and who can look.
        <Alert color="statusWarning" data-migrate-warn-more-locked="">
          {t('documents.migrateWarnMoreLockedSheets')}
        </Alert>
      )}

      {report.otherProjectsOnSourceVersion > 0 && (
        <Alert color="statusWarning" data-migrate-other-projects="">
          {t('documents.migrateOtherProjectsWarning', {
            projects: report.otherProjectsOnSourceVersion,
            documents: report.otherDocumentsOnSourceVersion,
          })}
        </Alert>
      )}

      {(report.lostFormulaOverrides ?? 0) > 0 && (
        // ✎ D-461: the move does not block (it is not `dataLoss`), but the person must know BEFORE applying: manual values
        // instead of formulas that the target version does not allow will be replaced by the formula (log — "Formula restored").
        <Alert color="statusWarning" data-migrate-lost-formula-overrides="">
          {t('documents.migrateLostFormulaOverrides', { count: report.lostFormulaOverrides ?? 0 })}
        </Alert>
      )}

      {(report.lockedSheetsCarried ?? 0) > 0 && (
        <Alert color="statusWarning" data-migrate-locked-carried="">
          {t('documents.migrateLockedCarried', { count: report.lockedSheetsCarried ?? 0 })}
        </Alert>
      )}

      <ApprovedMarks report={report} name={name} />

      {(report.warnings ?? []).some((w) => w.code === 'calculationOwed') && (
        // The list above knows only what the move changes: a calculation that is still owed may mark other approved months.
        <Alert color="statusWarning" data-migrate-warn-calculation-owed="">
          {t('documents.migrateWarnCalculationOwed')}
        </Alert>
      )}

      {report.canApply ? (
        <Alert color="statusSuccess" data-migrate-can-apply="">
          {t('documents.migrateCanApply')}
        </Alert>
      ) : (
        <Alert color="statusError" data-migrate-refused="">
          <Stack gap="xs">
            {report.refusals.map((reason) => (
              <Text key={reason} size="sm">
                {refusalText(reason)}
              </Text>
            ))}
            {(report.lockedSheetsAffected ?? 0) > 0 && (
              <Stack gap="xs" data-migrate-locked-affected="">
                <Text size="sm">{t('documents.migrateLockedAffected', { count: report.lockedSheetsAffected ?? 0 })}</Text>
                {report.items.some((item) => item.kind === BindingsDiffer) && (
                  <Text size="sm" data-migrate-bindings-differ="">
                    {t('documents.migrateBindingsDifferHint')}
                  </Text>
                )}
                {affected.map((item) => (
                  // A new tab: the report of the check stays open.
                  <Anchor
                    size="xs"
                    key={`${String(item.documentId)}|${item.sheetCode}|${String(item.periodKey)}`}
                    href={`/documents/${String(item.documentId)}?periodKey=${String(item.periodKey)}`}
                    target="_blank"
                    rel="noreferrer"
                  >
                    {lockedItemText(item, name)}
                  </Anchor>
                ))}
                <MoreSheets total={report.lockedSheetsAffected ?? 0} shown={affected.length} unseen={unseen} of="locked" />
              </Stack>
            )}
            {(report.lockedOverridesLost ?? 0) > 0 && (
              <Stack gap="xs" data-migrate-locked-overrides="">
                <Text size="sm">{t('documents.migrateLockedOverrides', { count: report.lockedOverridesLost ?? 0 })}</Text>
                {overridden.map((item) => (
                  <Text size="xs" key={`o|${String(item.documentId)}|${item.sheetCode}|${String(item.periodKey)}`}>
                    {lockedItemText(item, name)}
                  </Text>
                ))}
                <MoreSheets total={report.lockedOverrideSheets ?? overridden.length} shown={overridden.length} unseen={unseen} of="overrides" />
              </Stack>
            )}
            {report.blockedGrantCount !== null && report.blockedGrantCount !== undefined && report.blockedGrantCount > 0 && (
              <Text size="sm" data-migrate-blocked-grants="">
                {t('documents.migrateGrantsNotMappedCount', { count: report.blockedGrantCount })}
              </Text>
            )}
          </Stack>
        </Alert>
      )}

      {shown.length > 0 && (
        <Table withTableBorder striped aria-label={t('documents.migrateVersionTitle')}>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('documents.migrateItemPath')}</Table.Th>
              <Table.Th>{t('documents.migrateItemKind')}</Table.Th>
              <Table.Th>{t('documents.migrateItemValues')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {shown.map((item) => (
              <Table.Tr key={`${item.path}|${item.kind}|${item.field ?? ''}`}>
                <Table.Td>
                  {item.path}
                  {item.field !== null && item.field !== undefined && (
                    <Text span size="xs" c="dimmed">
                      {` ${migrationChangeText(item.field, item.oldValue, item.newValue)}`}
                    </Text>
                  )}
                  {(item.field === null || item.field === undefined) && item.newValue !== null && item.newValue !== undefined && (
                    <Text span size="xs" c="dimmed">
                      {` ${item.newValue}`}
                    </Text>
                  )}
                </Table.Td>
                <Table.Td>{itemKindText(item.kind)}</Table.Td>
                <Table.Td>{item.values}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}

      {(hidden > 0 || report.itemsTruncated) && (
        <Text size="xs" c="dimmed">
          {report.itemsTruncated ? t('documents.migrateMoreItemsUnknown') : t('documents.migrateMoreItems', { count: hidden })}
        </Text>
      )}
    </Stack>
  );
}

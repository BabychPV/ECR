import { useEffect, useRef, useState, type JSX } from 'react';
import { useReturnFocusOnUnmount } from '@/shared/a11y/focus';
import { Alert, Button, Group, Modal, Progress, Radio, SegmentedControl, Select, Stack, Table, Text, TextInput } from '@mantine/core';
import { useMutation, useQuery } from '@tanstack/react-query';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { formatPeriodKey } from '@/shared/format';
import { t } from '@/shared/i18n';
import { rowKeyText } from '@/features/grid/rowKeyText';
import { useSettledAction } from '@/features/grid/settleEdits';
import { isActiveJob } from '@/features/jobs/myTasks';
import { useJobStatus } from '@/features/jobs/useJobStatus';
import {
  BackupConfirmationThreshold,
  getVersionMigrationTargets,
  migrateDocumentVersion,
  startMigrateDocumentVersion,
  type VersionMigrationMode,
  type VersionMigrationRangeChoice,
  type VersionMigrationReport,
} from './versionMigrationApi';

/** Скільки відмінностей показувати в діалозі; решта — лічильником. */
const ShownItems = 50;

/**
 * Підпис причини відмови. Ключі — ЛІТЕРАЛАМИ, а не складанням рядка: сторож
 * каталогу шукає в клієнті саме літерали, і складений ключ пройшов би повз.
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
    // ✎ V-7: ручні значення (D-461) на поданих/затверджених аркушах, яких ціль не дозволяє.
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
    // ✎ LAND-YEAR L3 (B-static): якір року порожній, місяці року не згодні в немісячній комірці.
    case 'nonMonthConflict':
      return t('documents.migrateRefusalNonMonthConflict');
    default:
      return reason;
  }
}

/** Підпис виду відмінності; ключі — літералами (див. {@link refusalText}). */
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
    // ✎ D-461: ручне значення замість формули не переїде ручним — комірку знову рахує формула цільової версії.
    case 'OverrideLost':
      return t('documents.migrateKindOverrideLost');
    default:
      return kind;
  }
}

export interface VersionMigrationDialogProps {
  readonly documentId: number;

  /** Закрити діалог (скасування або успішний перенос). */
  readonly onClose: () => void;

  /** Фонова задача переносу, яку тримає сторінка; `null` - переносу немає. */
  readonly jobId: string | null;

  /** Сторінка запам'ятовує (або забуває, `null`) задачу переносу. */
  readonly onJobChange: (jobId: string | null) => void;
}

/**
 * «Перенести на нову версію шаблону» (ФВ-7.5): явна операція з попереднім
 * переглядом наслідків.
 *
 * ⛔ Кнопка переносу доступна ЛИШЕ після сухого прогону для ТІЄЇ САМОЇ пари
 * «версія × режим», і лише якщо звіт каже «можна». Будь-яка зміна вибору
 * скидає звіт: підтверджувати людина мусить те, що бачила, а не попередній
 * вибір. Сервер однаково перераховує план під блоком проєкту — клієнтська
 * умова лише не дає натиснути навмання.
 *
 * ⚠ Версія шаблону живе на проєкті, тож переносяться всі документи проєкту —
 * звіт каже скільки, і діалог показує це першим рядком.
 *
 * ⚠ Діалог монтується заново на кожне відкриття (див. `VersionMigrationAction.tsx`),
 * тож вибір і звіт щоразу починаються з нуля без окремого скидання.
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
  // AN-39/L8-09: звіт несе ключ вибору, для якого його отримано; показується лише за збігу.
  const [reportState, setReportState] = useState<{ key: string; result: VersionMigrationReport } | null>(null);
  // RPT-STABLE Part B: «увесь проєкт» / «з місяця X». Зміна обсягу чи X знецінює звіт, як і версія з режимом.
  const [range, setRange] = useState<VersionMigrationRangeChoice>('WholeProject');
  const [fromPeriod, setFromPeriod] = useState<number | null>(null);
  const fromMonth = range === 'FromMonth';
  const selectionKey = `${targetId ?? ''}|${mode}|${range}|${fromMonth ? String(fromPeriod ?? '') : ''}`;
  const report = reportState !== null && reportState.key === selectionKey ? reportState.result : null;
  // ACC-OW: людина відмовилася від перезапису для цього вибору (скидається разом зі звітом).
  const [overwriteDeclined, setOverwriteDeclined] = useState(false);
  const overwriteAccepted = report?.guardedOverwriteAccepted === true;
  // KI-2: від порогу значень сервер вимагає підтвердження резервної копії (інакше 422/Failed migrateBackupRequired).
  const [backupConfirmation, setBackupConfirmation] = useState('');
  const [backupTouched, setBackupTouched] = useState(false);
  const backupRequired = report !== null && report.transferredValues >= BackupConfirmationThreshold;
  const backupMissing = backupRequired && backupConfirmation.trim() === '';
  const backupRef = useRef<HTMLInputElement>(null);
  // CL-13: «Так»/«Ні» розмонтовують пропозицію разом із сфокусованою кнопкою - фокус падав на `body`.
  // Куди його віддати, вирішується ПІСЛЯ відповіді: «Ні» → «Сухий прогін», «Так» → «Перенести».
  const dryRunButtonRef = useRef<HTMLButtonElement>(null);
  const applyButtonRef = useRef<HTMLButtonElement>(null);
  const focusAfterOffer = useRef<'dryRun' | 'apply' | null>(null);

  // Поле з'являється після сухого прогону - фокус на нього, щоб нове обов'язкове поле не лишилося непоміченим.
  useEffect(() => {
    if (backupRequired) {
      backupRef.current?.focus();
    }
  }, [backupRequired]);

  const targets = useQuery({
    queryKey: ['document', documentId, 'migrate-version-targets'],
    queryFn: () => getVersionMigrationTargets(documentId),
  });

  // AN-39/L8-14: відмову показує ErrorAlert у діалозі (`dryRun.error`/`apply.error`) -
  // без `handled` глобальна сітка додавала другий тост.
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

  // D-2 RC15B: перенос іде ФОНОВОЮ задачею - POST дає `jobId`, який тримає СТОРІНКА (`jobId`/`onJobChange`):
  // завершення (інвалідація кешів, тост) теж на сторінці (`useMigrationJobCompletion`) і переживає закриття
  // діалогу. Тут - лише показ стану і прогресу тією самою задачею (запит `['job', id]` спільний).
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
    onSuccess: (accepted) => onJobChange(accepted.jobId),
  });

  const job = useJobStatus(jobId);
  const jobState = job.data?.state ?? null;
  // Задача поставлена, але стан ще не приїхав, - теж "йде": кнопка не повинна блимнути активною.
  const jobRunning = jobId !== null && job.error === null && (jobState === null || isActiveJob(jobState));
  const jobFailed = jobState === 'Failed' || jobState === 'Cancelled';
  const jobMessage = job.data?.message ?? null;

  const { reset: resetApply } = apply;

  // Будь-яка зміна вибору знецінює звіт - див. коментар до компонента. Задачу ця зміна НЕ скидає: діалог
  // монтується й при відкритті над задачею, що ще йде, і скидання на монтуванні губило б її.
  useEffect(() => {
    setReportState(null);
    setOverwriteDeclined(false);
    setBackupTouched(false);
    // Підтвердження копії належить саме цьому вибору «версія × режим»: не переносити його в інший.
    setBackupConfirmation('');
    resetApply();
  }, [targetId, mode, range, fromPeriod, resetApply]);

  const options = (targets.data?.targets ?? []).map((v) => ({ value: String(v.id), label: v.version }));
  // AN-28 P2-2: зайнятість і на час збереження набраного перед Apply.
  const settled = useSettledAction(apply.isPending);
  const busy = dryRun.isPending || apply.isPending || settled.settling || jobRunning;

  useEffect(() => {
    const want = focusAfterOffer.current;
    if (want === null || busy) return;
    focusAfterOffer.current = null;
    // Нове обов'язкове поле копії саме бере фокус (ефект вище) - не відбирати.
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
              // «Ні» не липке: новий сухий прогін знову пропонує перезапис.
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
              // ⛔ B149 (KIT §6.9): після `Succeeded` сторінка ще перечитує ВСІ запити й лише потім закриває діалог —
              // задача вже не «йде», звіт «можна» на місці, і клік ставив другий перенос. Нова спроба — лише після
              // відмови задачі або зміни вибору (обидва скидають `jobId`).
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
 * ACC-OW: звіт відмовлено ЛИШЕ через `guardedWithData`, і всі такі значення - під новою комірочною формулою
 * (`guardedOverwritable === guardedValues`): тоді людині пропонують перезапис. Інша причина або значення поза
 * формулою (звуження, тип, одиниця...) - прапор їх не зніме, пропозиції немає.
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

interface OverwriteOfferProps {
  readonly report: VersionMigrationReport;
  readonly busy: boolean;
  readonly onYes: () => void;
  readonly onNo: () => void;
}

/** Підтвердження перезапису: перелік комірок (без значень) і «Так/Ні». */
function OverwriteOffer({ report, busy, onYes, onNo }: OverwriteOfferProps): JSX.Element {
  const items = report.guardedOverwrittenItems ?? [];
  const noRef = useRef<HTMLButtonElement>(null);

  // Безпечна дія («Ні») - у фокусі при появі пропозиції: Enter випадково не перезапише дані.
  useEffect(() => {
    noRef.current?.focus();
  }, []);

  return (
    // `role="alert"` - скрінрідер оголошує появу пропозиції (вона з'являється після дії, а не при відкритті).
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

/** Звіт сухого прогону: скільки документів, що переїде, що завадить. */
function MigrationReport({ report }: { readonly report: VersionMigrationReport }): JSX.Element {
  const shown = report.items.slice(0, ShownItems);
  const hidden = report.items.length - shown.length;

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
          {t('documents.migrateEffectiveFrom', { period: formatPeriodKey(report.effectiveFromPeriodKey) })}
        </Text>
      )}

      {(report.warnings ?? []).some((w) => w.code === 'effectiveFromShiftedToJanuary') && (
        // Q-17 «рік-сімейство»: запитаний X не збігається з реальним початком - людина мусить це побачити ДО застосування.
        <Alert color="statusWarning" data-migrate-warn-january="">
          {t('documents.migrateWarnEffectiveFromJanuary', {
            requested: report.fromPeriodKey != null ? formatPeriodKey(report.fromPeriodKey) : '',
            effective: report.effectiveFromPeriodKey != null ? formatPeriodKey(report.effectiveFromPeriodKey) : '',
          })}
        </Alert>
      )}

      {(report.warnings ?? []).some((w) => w.code === 'headerFieldsLostForAllPeriods') && (
        // B2 L2 (3б): поле шапки, прибране в новій версії, втрачає значення для ВСІХ періодів - видно ДО застосування.
        <Alert color="statusWarning" data-migrate-warn-header-lost="">
          {t('documents.migrateWarnHeaderFieldsLost')}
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
        // ✎ D-461: перенос не блокує (це не `dataLoss`), але людина мусить знати ДО застосування: ручні значення
        // замість формул, які цільова версія не дозволяє, замінить формула (журнал — «Formula restored»).
        <Alert color="statusWarning" data-migrate-lost-formula-overrides="">
          {t('documents.migrateLostFormulaOverrides', { count: report.lostFormulaOverrides ?? 0 })}
        </Alert>
      )}

      {(report.lockedSheetsCarried ?? 0) > 0 && (
        <Alert color="statusWarning" data-migrate-locked-carried="">
          {t('documents.migrateLockedCarried', { count: report.lockedSheetsCarried ?? 0 })}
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
                {(report.lockedSheetItems ?? [])
                  .filter((item) => item.affected)
                  .slice(0, ShownItems)
                  .map((item) => (
                    <Text size="xs" key={`${String(item.documentId)}|${item.sheetCode}|${String(item.periodKey)}`}>
                      {t('documents.migrateLockedItem', {
                        sheet: item.sheetCode,
                        period: item.periodKey,
                        status: item.status,
                      })}
                    </Text>
                  ))}
              </Stack>
            )}
            {(report.lockedOverridesLost ?? 0) > 0 && (
              <Stack gap="xs" data-migrate-locked-overrides="">
                <Text size="sm">{t('documents.migrateLockedOverrides', { count: report.lockedOverridesLost ?? 0 })}</Text>
                {(report.lockedOverrideItems ?? []).slice(0, ShownItems).map((item) => (
                  <Text size="xs" key={`o|${String(item.documentId)}|${item.sheetCode}|${String(item.periodKey)}`}>
                    {t('documents.migrateLockedItem', {
                      sheet: item.sheetCode,
                      period: item.periodKey,
                      status: item.status,
                    })}
                  </Text>
                ))}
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
                      {` ${item.field}: ${item.oldValue ?? '—'} → ${item.newValue ?? '—'}`}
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
          {t('documents.migrateMoreItems', { count: hidden })}
        </Text>
      )}
    </Stack>
  );
}

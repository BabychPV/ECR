import { t } from '@/shared/i18n';

/**
 * Human-readable name of a background job type — for DISPLAY ONLY (audit pass 8, lane6,
 * item 8).
 *
 * ⛔ Toasts (`workflow.recalcQueued`, `sources.queued`) and the
 * `/admin/jobs` list showed RAW .NET names literally:
 * `IRecalculationJob-a1b2…` (`jobId`, `QuartzJobScheduler.EnqueueAsync` —
 * `$"{typeof(TJob).Name}-{Guid.NewGuid():N}"`) and
 * `Ecr.Application.Ports.IRecalculationJob` (`jobCode`,
 * `QuartzJobScheduler.JobCodeKey` — `typeof(TJob).FullName`). Both fields are
 * needed by the server for internal matching of progress to the job type —
 * changing their FORMAT in storage or the API is risky for jobs already in the queue
 * (a job enqueued before the fix and one enqueued after would have a different
 * identifier format). So the fix is cosmetic, in rendering only.
 *
 * ⚠ The list of types repeats verbatim the `IBackgroundJob` interfaces from
 * `IBackgroundJobScheduler.cs`. An unknown type (a new job not yet added here)
 * is not hidden — the plain type name is shown, not an invented one.
 */
const KindKeys: Record<string, string> = {
  IRecalculationJob: 'jobs.kind.recalculation',
  IFormulaRecalculationJob: 'jobs.kind.formulaRecalculation',
  IExcelExportJob: 'jobs.kind.excelExport',
  IExcelImportJob: 'jobs.kind.excelImport',
  IMigrateDocumentVersionJob: 'jobs.kind.migrateDocumentVersion',
  IMaterializeCollectedDataJob: 'jobs.kind.materializeCollectedData',
  ICollectionJob: 'jobs.kind.collection',
  ISourceEventSyncJob: 'jobs.kind.sourceEventSync',
  IRowWindowFetchJob: 'jobs.kind.rowWindowFetch',
  ISourceRefreshJob: 'jobs.kind.sourceRefresh',
  IRevalidateDocumentJob: 'jobs.kind.revalidateDocument',
  IConsistencyCheckJob: 'jobs.kind.consistencyCheck',
  IOrphanScanJob: 'jobs.kind.orphanScan',
  IRegistryImpactRecalculationJob: 'jobs.kind.registryImpactRecalculation',
  // Queues the documents of a project whose months were opened or migrated, one job per document.
  IProjectMonthsRecalculationJob: 'jobs.kind.projectMonthsRecalculation',
  // ✎ D-451: one-off "send now" of sheet emails (submitted/returned).
  IOutboxFlushJob: 'jobs.kind.outboxFlush',
  // D-476: FLERT gas-composition sync — "Sync now" (marker) and daily (a concrete class).
  IFlertCompositionSyncJob: 'jobs.kind.flertCompositionSync',
  // ✎ integ-calc-subject: calculation run without a document (subject, e.g. FLERT_INT_SG flares).
  ICalcSubjectRunJob: 'jobs.kind.calcSubjectRun',
  // ✎ PERF-1: run of a calculation STREAM — the same kind for a human, a different queue lane (recalc, worker pool).
  ICalcSubjectStreamRunJob: 'jobs.kind.calcSubjectRun',
  // ✎ integ-calc-pi-1: sync of the calculation stream with PI (stream schedule and the "Sync" button).
  ICalcSubjectSyncJob: 'jobs.kind.calcSubjectSync',
  ISourceDeletionPurgeJob: 'jobs.kind.sourceDeletionPurge', // ✎ integ-source-delete-cascade: purge from the recycle bin
  // ✎ integ-flert-ui (AC-4): gas-composition stamp pass — itself puts open periods up for recalculation.
  ICalcSubjectCompositionJob: 'jobs.kind.calcSubjectComposition',
  // ✎ P-4b (D-479): SSRS views after publishing a template version — in the background.
  IReportViewsJob: 'jobs.kind.reportViews',
  // Once after an update: which registries the published versions read.
  IRegistryUseCompletionJob: 'jobs.kind.registryUseCompletion',
  // Once after an update: the months of the rows of year tables.
  IRowMonthFillJob: 'jobs.kind.rowMonthFill',
  // ✎ integ-archive-test-trigger: manual start of the transfer conductor (test stands only) — the same job kind.
  IArchiveTransferJob: 'jobs.kind.archiveTransfer',
  // ⛔ FP-7 (pass "from the first face" 2026-10-11): recurring jobs are registered by a CONCRETE
  // class, not by a marker interface (`typeof(TJob).FullName`), so the `/admin/jobs` list
  // showed `NotificationJob`, `PeriodStateJob`, `RowWindowRefetchJob` next to "Recalculation".
  ArchiveJob: 'jobs.kind.archive',
  // ✎ project-window (stage 7, batch 2, P7a): nightly conductor moving a year to the archive.
  ArchiveTransferJob: 'jobs.kind.archiveTransfer',
  // CL-25 (B-11): the consistency check is also recurring and is registered by the concrete class
  // `ConsistencyCheckJob` — without this row ru/kz kept the English fallback "Consistency check".
  ConsistencyCheckJob: 'jobs.kind.consistencyCheck',
  CalcSubjectCompositionJob: 'jobs.kind.calcSubjectComposition',
  FlertCompositionSyncJob: 'jobs.kind.flertCompositionSync',
  // `RecurringScheduleService` schedules the CONCRETE `OrphanScanJob` (not `IOrphanScanJob`).
  DatasetRangeCheckJob: 'jobs.kind.datasetRangeCheck',
  OrphanScanJob: 'jobs.kind.orphanScan',
  NotificationJob: 'jobs.kind.notification',
  OutboxRetryJob: 'jobs.kind.outboxRetry',
  PartitionCheckJob: 'jobs.kind.partitionCheck',
  PeriodStateJob: 'jobs.kind.periodState',
  // ✎ project-window (stage 5b): hourly year-transition task.
  ProjectRolloverJob: 'jobs.kind.projectRollover',
  ProjectAutoArchiveJob: 'jobs.kind.projectAutoArchive',
  RegistrySyncJob: 'jobs.kind.registrySync',
  ReportRetentionJob: 'jobs.kind.reportRetention',
  RowWindowRefetchJob: 'jobs.kind.rowWindowRefetch',
  SubmissionSnapshotRetentionJob: 'jobs.kind.submissionSnapshotRetention',
  // Q-17: nightly cleanup of displaced calculation results.
  SupersededResultsSweepJob: 'jobs.kind.supersededResultsSweep',
};

/** Simple type name from the full one (`Ecr.Application.Ports.IRecalculationJob`). */
function simpleTypeName(value: string): string {
  return value.includes('.') ? value.slice(value.lastIndexOf('.') + 1) : value;
}

/**
 * Human-readable job type name from `jobCode` (the full type name — the same for
 * every instance of a job of this kind).
 */
export function jobKindLabel(jobCode: string): string {
  const key = KindKeys[simpleTypeName(jobCode)];

  return key === undefined ? readableTypeName(simpleTypeName(jobCode)) : t(key);
}

/**
 * Fallback label for an unknown type: `IRegistrySyncJob` → "Registry sync". Strips the .NET wrapper
 * (`I…Job`) and splits PascalCase into words — this is neither a translation nor an invention, but the same name, only
 * readable. A new job missing from `KindKeys` is seen by the administrator in words, not as a class name;
 * a catalogue key is added when a ru/kz translation is needed.
 */
function readableTypeName(name: string): string {
  const core = name.replace(/^I(?=[A-Z])/, '').replace(/Job$/, '');
  const words = core.replace(/([a-z0-9])([A-Z])/g, '$1 $2').trim();

  if (words === '') return name;

  return words.charAt(0).toUpperCase() + words.slice(1).toLowerCase();
}

/** Format of the `jobId` of an ordinary (non-recurring) enqueue — `Type-GUID32`. */
const InstanceIdPattern = /^([A-Za-z]\w*)-([0-9a-fA-F]{32})$/;

/**
 * Format of the `jobId` of an enqueue with a target in Quartz — `Type~target~GUID32`
 * (`QuartzJobScheduler.TargetPrefixOf`: `~` is impossible in either the target code or the
 * GUID). This is how coalesced jobs are enqueued (`EnqueueCoalescedAsync`,
 * `EnqueueSupersedingAsync`) — the source event sync is enqueued only this way.
 * The queue in the database (`DbBackgroundJobScheduler`) keeps the target in a separate column and yields
 * an ordinary `Type-GUID32`.
 */
const TargetedIdPattern = /^([A-Za-z]\w*)(~[^~]*~[0-9a-fA-F]{32})$/;

/**
 * `jobId` with a human-readable type but the SAME instance GUID — the row
 * stays suitable for recognising a specific job (copy it, paste it
 * into the search on `/admin/jobs`), and not merely a translation like "some recalculation".
 *
 * ⚠ A format the function does not recognise (a recurring job:
 * `QuartzJobScheduler.ScheduleRecurringAsync` encodes the key as `Type:fingerprint`,
 * without GUID) is returned UNCHANGED — this is the same fallback principle
 * as `jobKindLabel` above: do not invent a look for what is not recognised.
 */
export function humanizeJobId(jobId: string): string {
  const instance = InstanceIdPattern.exec(jobId);
  if (instance !== null) {
    const [, typeName, guid] = instance;
    const key = KindKeys[typeName!];

    return key === undefined ? jobId : `${t(key)}-${guid}`;
  }

  // ⚠ The target and GUID stay verbatim: they are what the job is searched by.
  const targeted = TargetedIdPattern.exec(jobId);
  if (targeted === null) return jobId;

  const [, typeName, rest] = targeted;
  const key = KindKeys[typeName!];

  return key === undefined ? jobId : `${t(key)}${rest}`;
}

/**
 * The inverse of {@link humanizeJobId}: a string pasted into "Job id" on
 * `/admin/jobs` → the real `jobId` for `GET /api/v1/jobs/{id}`.
 *
 * ⛔ The toast "Recalculation queued as job {job}." shows `humanizeJobId`, while the
 * server knows only the raw `IRecalculationJob-…`: scenario N-K1 ("number from the
 * toast → Job id → Watch") gave 404. Only the exact label of a
 * known type before the same tail (`-GUID32` or `~target~GUID32`) is recognised;
 * the rest is returned unchanged — the raw `jobId` works too.
 */
export function rawJobId(input: string): string {
  const value = input.trim();
  for (const typeName of Object.keys(KindKeys)) {
    // ⚠ Via jobKindLabel, not a direct call of the translation with a variable key:
    // the EndpointCoverageTests.DynamicKeySites guard counts such places (there are 3).
    const label = jobKindLabel(typeName);
    if (!value.startsWith(label)) continue;

    const rest = value.slice(label.length);
    if (/^-[0-9a-fA-F]{32}$/.test(rest) || /^~[^~]*~[0-9a-fA-F]{32}$/.test(rest)) {
      return `${typeName}${rest}`;
    }
  }

  return value;
}

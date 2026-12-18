import { t } from '@/shared/i18n';

/**
 * Людська назва типу фонової задачі — ЛИШЕ для показу (аудит-пас 8, lane6,
 * п.8).
 *
 * ⛔ Тости (`workflow.recalcQueued`, `sources.queued`) і
 * перелік `/admin/jobs` показували СИРІ .NET-імена буквально:
 * `IRecalculationJob-a1b2…` (`jobId`, `QuartzJobScheduler.EnqueueAsync` —
 * `$"{typeof(TJob).Name}-{Guid.NewGuid():N}"`) і
 * `Ecr.Application.Ports.IRecalculationJob` (`jobCode`,
 * `QuartzJobScheduler.JobCodeKey` — `typeof(TJob).FullName`). Обидва поля
 * потрібні серверу для внутрішнього зіставлення прогресу з типом задачі —
 * міняти їхній ФОРМАТ у сховищі чи API ризиковано для задач, що вже в черзі
 * (задача, поставлена до фіксу, і задача, поставлена після, мали б різний
 * формат ідентифікатора). Тому фікс — косметичний, лише в рендерингу.
 *
 * ⚠ Перелік типів дослівно повторює інтерфейси `IBackgroundJob` з
 * `IBackgroundJobScheduler.cs`. Невідомий тип (нова задача, яку сюди ще не
 * додали) не ховається — показується проста назва типу, а не вигадана.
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
  IRevalidateDocumentJob: 'jobs.kind.revalidateDocument',
  IConsistencyCheckJob: 'jobs.kind.consistencyCheck',
  IOrphanScanJob: 'jobs.kind.orphanScan',
  IRegistryImpactRecalculationJob: 'jobs.kind.registryImpactRecalculation',
  // ✎ D-451: разове «відправити зараз» листів аркуша (подано/повернуто).
  IOutboxFlushJob: 'jobs.kind.outboxFlush',
  // D-476: синк складу газу FLERT — «Синхронізувати зараз» (маркер) і щоденний (конкретний клас).
  IFlertCompositionSyncJob: 'jobs.kind.flertCompositionSync',
  // ✎ integ-calc-subject: прогін розрахунку без документа (суб'єкт, напр. факели FLERT_INT_SG).
  ICalcSubjectRunJob: 'jobs.kind.calcSubjectRun',
  // ✎ PERF-1: прогін ПОТОКУ розрахунку — той самий вид для людини, інший лейн черги (recalc, пул воркера).
  ICalcSubjectStreamRunJob: 'jobs.kind.calcSubjectRun',
  // ✎ integ-calc-pi-1: синк потоку розрахунку з PI (розклад потоку і кнопка «Синхронізувати»).
  ICalcSubjectSyncJob: 'jobs.kind.calcSubjectSync',
  ISourceDeletionPurgeJob: 'jobs.kind.sourceDeletionPurge', // ✎ integ-source-delete-cascade: стирання з кошика
  // ✎ integ-flert-ui (AC-4): прохід штампів складу газу — сам ставить відкриті періоди на перерахунок.
  ICalcSubjectCompositionJob: 'jobs.kind.calcSubjectComposition',
  // ✎ P-4b (D-479): вʼюхи SSRS після публікації версії шаблону — у фоні.
  IReportViewsJob: 'jobs.kind.reportViews',
  // ✎ integ-archive-test-trigger: ручний запуск диригента перенесення (лише тестові стенди) — той самий вид задачі.
  IArchiveTransferJob: 'jobs.kind.archiveTransfer',
  // ⛔ FP-7 (прохід «від першого обличчя» 2026-10-11): повторювані задачі реєструються КОНКРЕТНИМ
  // класом, а не маркером-інтерфейсом (`typeof(TJob).FullName`), тож у переліку `/admin/jobs`
  // стояли `NotificationJob`, `PeriodStateJob`, `RowWindowRefetchJob` поряд з «Recalculation».
  ArchiveJob: 'jobs.kind.archive',
  // ✎ project-window (етап 7, порція 2, P7a): нічний диригент перенесення року в архів.
  ArchiveTransferJob: 'jobs.kind.archiveTransfer',
  // CL-25 (B-11): перевірка узгодженості теж повторювана й реєструється конкретним класом
  // `ConsistencyCheckJob` — без цього рядка в ru/kz лишалося англійське запасне «Consistency check».
  ConsistencyCheckJob: 'jobs.kind.consistencyCheck',
  CalcSubjectCompositionJob: 'jobs.kind.calcSubjectComposition',
  FlertCompositionSyncJob: 'jobs.kind.flertCompositionSync',
  // `RecurringScheduleService` планує КОНКРЕТНИЙ `OrphanScanJob` (а не `IOrphanScanJob`).
  DatasetRangeCheckJob: 'jobs.kind.datasetRangeCheck',
  OrphanScanJob: 'jobs.kind.orphanScan',
  NotificationJob: 'jobs.kind.notification',
  OutboxRetryJob: 'jobs.kind.outboxRetry',
  PartitionCheckJob: 'jobs.kind.partitionCheck',
  PeriodStateJob: 'jobs.kind.periodState',
  // ✎ project-window (етап 5b): щогодинне завдання переходу року.
  ProjectRolloverJob: 'jobs.kind.projectRollover',
  ProjectAutoArchiveJob: 'jobs.kind.projectAutoArchive',
  RegistrySyncJob: 'jobs.kind.registrySync',
  ReportRetentionJob: 'jobs.kind.reportRetention',
  RowWindowRefetchJob: 'jobs.kind.rowWindowRefetch',
  SubmissionSnapshotRetentionJob: 'jobs.kind.submissionSnapshotRetention',
  // Q-17: нічне прибирання витіснених результатів розрахунку.
  SupersededResultsSweepJob: 'jobs.kind.supersededResultsSweep',
};

/** Просте ім'я типу з повного (`Ecr.Application.Ports.IRecalculationJob`). */
function simpleTypeName(value: string): string {
  return value.includes('.') ? value.slice(value.lastIndexOf('.') + 1) : value;
}

/**
 * Людська назва типу задачі з `jobCode` (повне ім'я типу — те саме для
 * кожного екземпляра задачі цього виду).
 */
export function jobKindLabel(jobCode: string): string {
  const key = KindKeys[simpleTypeName(jobCode)];

  return key === undefined ? readableTypeName(simpleTypeName(jobCode)) : t(key);
}

/**
 * Запасний підпис невідомого типу: `IRegistrySyncJob` → «Registry sync». Прибирає .NET-обгортку
 * (`I…Job`) і розбиває PascalCase на слова — це не переклад і не вигадка, а та сама назва, лише
 * читабельна. Нову задачу, якої немає в `KindKeys`, адміністратор бачить словами, а не ім'ям класу;
 * ключ каталогу додають, коли потрібен переклад ru/kz.
 */
function readableTypeName(name: string): string {
  const core = name.replace(/^I(?=[A-Z])/, '').replace(/Job$/, '');
  const words = core.replace(/([a-z0-9])([A-Z])/g, '$1 $2').trim();

  if (words === '') return name;

  return words.charAt(0).toUpperCase() + words.slice(1).toLowerCase();
}

/** Формат `jobId` звичайної (не повторюваної) постановки — `Тип-GUID32`. */
const InstanceIdPattern = /^([A-Za-z]\w*)-([0-9a-fA-F]{32})$/;

/**
 * Формат `jobId` постановки з ціллю в Quartz — `Тип~ціль~GUID32`
 * (`QuartzJobScheduler.TargetPrefixOf`: `~` неможливий ні в коді цілі, ні в
 * GUID). Так ставляться злиті задачі (`EnqueueCoalescedAsync`,
 * `EnqueueSupersedingAsync`) — синк подій джерела лише так і ставиться.
 * Черга в базі (`DbBackgroundJobScheduler`) тримає ціль окремою колонкою і дає
 * звичайний `Тип-GUID32`.
 */
const TargetedIdPattern = /^([A-Za-z]\w*)(~[^~]*~[0-9a-fA-F]{32})$/;

/**
 * `jobId` з людським видом типу, але ТИМ САМИМ GUID екземпляра — рядок
 * лишається придатним для впізнання конкретної задачі (скопіювати, вставити
 * у пошук на `/admin/jobs`), а не лише перекладом «якийсь перерахунок».
 *
 * ⚠ Формат, якого функція не впізнає (повторювана задача:
 * `QuartzJobScheduler.ScheduleRecurringAsync` кодує ключ як `Тип:відбиток`,
 * без GUID), повертається БЕЗ ЗМІН — це той самий принцип запасного варіанту,
 * що й `jobKindLabel` вище: не вигадувати вигляд для того, чого не впізнано.
 */
export function humanizeJobId(jobId: string): string {
  const instance = InstanceIdPattern.exec(jobId);
  if (instance !== null) {
    const [, typeName, guid] = instance;
    const key = KindKeys[typeName!];

    return key === undefined ? jobId : `${t(key)}-${guid}`;
  }

  // ⚠ Ціль і GUID лишаються дослівно: за ними задачу й шукають.
  const targeted = TargetedIdPattern.exec(jobId);
  if (targeted === null) return jobId;

  const [, typeName, rest] = targeted;
  const key = KindKeys[typeName!];

  return key === undefined ? jobId : `${t(key)}${rest}`;
}

/**
 * Зворотне до {@link humanizeJobId}: рядок, вставлений у «Job id» на
 * `/admin/jobs`, → справжній `jobId` для `GET /api/v1/jobs/{id}`.
 *
 * ⛔ Тост «Recalculation queued as job {job}.» показує `humanizeJobId`, а
 * сервер знає лише сирий `IRecalculationJob-…`: сценарій Н-К1 («номер з
 * тосту → Job id → Watch») давав 404. Впізнається лише точний підпис
 * відомого типу перед тим самим хвостом (`-GUID32` або `~ціль~GUID32`);
 * решта повертається без змін — сирий `jobId` теж працює.
 */
export function rawJobId(input: string): string {
  const value = input.trim();
  for (const typeName of Object.keys(KindKeys)) {
    // ⚠ Через jobKindLabel, а не прямий виклик перекладу з ключем-змінною:
    // сторож EndpointCoverageTests.DynamicKeySites рахує такі місця (їх 3).
    const label = jobKindLabel(typeName);
    if (!value.startsWith(label)) continue;

    const rest = value.slice(label.length);
    if (/^-[0-9a-fA-F]{32}$/.test(rest) || /^~[^~]*~[0-9a-fA-F]{32}$/.test(rest)) {
      return `${typeName}${rest}`;
    }
  }

  return value;
}

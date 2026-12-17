import { lazy, Suspense, useEffect, useState, type JSX } from 'react';
import { Button, Checkbox, Group, Modal, Progress, Stack, Text, UnstyledButton } from '@mantine/core';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Link, generatePath } from 'react-router-dom';
import type { JobSummary } from '@/api/types';
import { routes } from '@/app/routes';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { useCancelJob, useRecentJobs } from '@/features/jobs/api';
import { useJobStatus } from '@/features/jobs/useJobStatus';
import { projectsQuery } from '@/features/projects/allProjects';
import { isProjectRecalculation, progressOf, projectRecalcTitle, recalcProgressText } from '@/features/recalc/recalcProgress';
import { permissionLabel } from '@/features/security/permissionLabel';
import { useJobsSummary } from '@/features/jobs/useJobsSummary';
import { JobWindowsTab } from '@/features/jobs/windows/jobWindowsApi';
import {
  ForeignJobPermission,
  JobAttempt,
  JobResultLink,
  JobRetry,
  isOwnJobOf,
  jobAuthor,
  jobDocumentName,
} from '@/features/jobs/JobFacts';
import { badgeStateOf } from '@/features/workflow/jobFollow';
import { humanizeJobId, jobKindLabel, rawJobId } from '@/features/workflow/jobLabel';
import { formatDecimal } from '@/shared/format';
import { can, useSession } from '@/shared/session/useSession';
import { t } from '@/shared/i18n';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { useDetailPanel } from '@/shared/ui/DetailDrawer';
import { FilterBar, FilterInline, type FilterOption } from '@/shared/ui/FilterBar';
import { ListPage } from '@/shared/ui/ListPage';
import { ListTabs } from '@/shared/ui/ListTabs';
import type { StatItem, StatStripItems } from '@/shared/ui/StatStrip';
import { StatusBadge, statusKey } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { TwoLine } from '@/shared/ui/TwoLine';
import { useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';

/** Вміст шторки задачі — лінивим чанком: шторка закрита за замовчуванням (`L2`). */
const JobDetailBody = lazy(() => import('@/features/jobs/JobDetailBody'));

/** Вкладка «Statistics» — лінивим чанком: відкривають її рідше, ніж журнал (`D-132`). */
const JobStatisticsPanel = lazy(() => import('@/features/jobs/statistics/JobStatisticsPanel'));

/** Значення `?tab=` вкладки статистики; журнал — без параметра. */
const StatisticsTab = 'stats';

/** ✎ integ-job-windows-screen: вкладка «Schedules» (час фонових задач) — лінивим чанком. */
const JobWindowsPanel = lazy(() => import('@/features/jobs/windows/JobWindowsPanel'));

/** Діалог «Find a job by id» — лінивим чанком: потрібен рідко. */
const FindJobModal = lazy(() => import('@/features/jobs/FindJobModal'));

/** Адреса документа задачі — з реєстру маршрутів (`JobFacts` про маршрути не знає). */
function documentHrefOf(id: number): string {
  return generatePath(routes.documentDetail.path, { id: String(id) });
}

/**
 * Стани, у яких задачу ще є що скасовувати.
 *
 * ⛔ Перелік звірений з сервером, а не вигаданий: `CancelJobHandler.Active`
 * (`IntegrationHandlers.cs`) містить рівно `Queued` і `Running`, решта
 * (`Succeeded`, `Failed`, `Cancelled`) термінальні й дають `409`
 * (`ECR-JOB-0409`). Кнопка, показана термінальній задачі, — це підтвердження,
 * заздалегідь приречене на відмову сервера.
 */
const CancellableStates: readonly string[] = ['Queued', 'Running'];

/** Чи можна ще просити задачу зупинитися. */
export function isCancellable(state: string): boolean {
  return CancellableStates.includes(state);
}

/**
 * Чи показувати «Скасувати» (S-2 аудиту 2026-11, `D-496`): задача ще активна, і вона або власна, або в
 * користувача є `System.RunJob`. Чужу задачу з самим `System.ViewHealth` сервер відхилить `403`
 * (`CancelJobHandler`) — кнопки, яка не працює, бути не має.
 */
export function canCancelJob(state: string, isOwnJob: boolean, hasRunJob: boolean): boolean {
  return isCancellable(state) && (isOwnJob || hasRunJob);
}

/**
 * Стани фільтра «States».
 *
 * ⚠ Підписи — `t(statusKey('job', '…'))` ЛІТЕРАЛАМИ, а не в циклі за змінною:
 * сторож каталогу (`EndpointCoverageTests`) розбирає саме виклик із
 * літералом, і складений ключ лишився б для нього невидимим.
 */
function stateOptions(): readonly FilterOption[] {
  return [
    { value: 'Running', label: t(statusKey('job', 'Running')) },
    { value: 'Queued', label: t(statusKey('job', 'Queued')) },
    { value: 'Failed', label: t(statusKey('job', 'Failed')) },
    { value: 'Succeeded', label: t(statusKey('job', 'Succeeded')) },
    { value: 'SucceededWithErrors', label: t(statusKey('job', 'SucceededWithErrors')) },
    { value: 'SucceededWithIssues', label: t(statusKey('job', 'SucceededWithIssues')) },
    { value: 'FannedOut', label: t(statusKey('job', 'FannedOut')) },
    { value: 'Cancelled', label: t(statusKey('job', 'Cancelled')) },
  ];
}

/** Рядок, за яким шукає поле пошуку: назва, ідентифікатор, автор, документ, повідомлення. */
function searchText(job: JobSummary): string {
  return [
    projectRecalcTitle(job) ?? jobKindLabel(job.jobCode),
    humanizeJobId(job.jobId),
    job.jobId,
    jobAuthor(job.createdByDisplayName),
    // ✎ AC-7: і ім'я документа, і «Document N» — шукати можна за будь-яким.
    jobDocumentName(job) ?? '',
    job.documentId === null || job.documentId === undefined ? '' : t('jobs.openDocument', { id: job.documentId }),
    job.message ?? '',
  ]
    .join(' ')
    .toLocaleLowerCase();
}

/** Значення `?since=` для плитки «failed in 24 h». */
const FailedWindow = '24h';

function isWithinLastDay(updatedAt: string): boolean {
  return Date.now() - Date.parse(updatedAt) <= 24 * 60 * 60 * 1000;
}

/**
 * Журнал фонових задач (`/admin/jobs`).
 *
 * ⚠ UI-28 (макет `screens-ops.js` `/admin/jobs`, `32-jobs.png`; KIT.md §3):
 * шаблон переліку — пояснення під заголовком, смуга «виконуються / у черзі /
 * провалені», рядок фільтрів, таблиця без кнопок у рядку, шторка задачі
 * `?panel=<jobId>` з причиною провалу, кореляцією й діями.
 *
 * ⛔ До шаблону задачу стежили карткою над журналом, а «Watch», «Cancel job»,
 * «Restart» і «Download» стояли в КОЖНОМУ рядку: колонка дій займала третину
 * ширини, і при 1280 px таблиця вилазила за край (`X-22`). Дії переїхали в
 * підвал шторки — там вони стосуються однієї, явно обраної задачі.
 *
 * ⛔ Ідентифікатор відкритої задачі — в адресі (`?panel=`). Саме це посилання
 * надсилають адміністраторові зі словами «подивись, чому впало». Старі
 * посилання `?id=<jobId>` (`SourcesPage`, `RegistryImpactPage`, листи)
 * перекладаються в `?panel=` — вони й далі відкривають ту саму задачу.
 */
export function JobsPage(): JSX.Element {
  const queryClient = useQueryClient();
  const setParams = useUrlParamsSetter();

  const [panel, setPanel] = useDetailPanel();
  const [legacyId] = useUrlState('id');
  const [mine, setMine] = useUrlState('mine');
  const [tab] = useUrlState('tab');
  const [query] = useUrlState('q');
  const [type] = useUrlState('type');
  const [state] = useUrlState('state');
  // N4-03: плитка «failed in 24 h» ставить `state=Failed` + `since=24h`, щоб перелік рахувався тим самим
  // предикатом, що й число на плитці. Випадаючий фільтр стану лишається «усі провалені».
  const [since] = useUrlState('since');
  // ✎ UAT recalc-progress (a5): проєкт і батько розкладу — фільтри СЕРВЕРА (до стелі переліку), теж в адресі.
  const [projectParam] = useUrlState('project');
  const [parent] = useUrlState('parent');
  const projectFilter = projectParam === null || Number.isNaN(Number(projectParam)) ? null : Number(projectParam);
  const projects = useQuery({ ...projectsQuery });

  // ⚠ Старе посилання `?id=` — у `?panel=`, заміною історії: «Назад» не має
  // повертати на адресу, яка одразу ж переписується знову.
  useEffect(() => {
    if (legacyId !== null) setParams({ panel: rawJobId(legacyId), id: null });
  }, [legacyId, setParams]);

  // `since` має сенс лише при `state=Failed`: інакше (стан змінено/скинуто) залишок не має «прилипнути»
  // до наступного ручного вибору «Failed».
  useEffect(() => {
    if (since !== null && state !== 'Failed') setParams({ since: null });
  }, [since, state, setParams]);

  // ⛔ `BE-08`. «Лише мої» знятий за замовчуванням — екран відкривається лише з
  // правом `System.ViewHealth`, і для його власника звуження до своїх було б
  // несподіванкою. ✎ UI-28: прапорець — в адресі (`?mine=1`), як і решта
  // фільтрів рядка: «Назад» повертає ціле подання, а не половину.
  const mineOnly = mine === '1';
  const jobs = useRecentJobs(mineOnly, { projectId: projectFilter, parentJobId: parent });
  const all = jobs.data;

  const [finding, setFinding] = useState(false);

  // ⚠ Підтверджувана задача тримається ЦІЛКОМ, а не самим `jobId`: діалог
  // «справді скасувати?» називає, ЩО саме зупиняється.
  const [confirming, setConfirming] = useState<{ jobId: string } | null>(null);

  // ⚠ Відповідь на скасування — `202`, не новий стан: задача бачить токен і
  // закривається `Cancelled` на найближчій межі батчу. Тому інвалідуються ОБИДВА
  // ключі — перелік і стан задачі в шторці: `['job', id]` не є нащадком
  // `['jobs']`, і одна інвалідація лишила б відкриту шторку зі старим `Running`.
  const cancel = useCancelJob(() => {
    const cancelled = confirming;

    setConfirming(null);
    void queryClient.invalidateQueries({ queryKey: ['jobs'] });
    void queryClient.invalidateQueries({ queryKey: ['jobs-summary'] });

    if (cancelled !== null) {
      void queryClient.invalidateQueries({ queryKey: ['job', cancelled.jobId] });
    }
  });

  // ⚠ `ФВ-14.26`: спінер на кнопці — лише після 100 мс дії, не з першого кадру.
  const cancelLoading = usePendingLoading(cancel.isPending);

  /*
   * ⛔ Смуга — з `GET /jobs/summary` (LS-F), а не з переліку: перелік — лише
   * останні задачі, і лічба по ньому видавала б себе за стан усієї черги.
   * «failed in 24 h» з переліку не порахувати взагалі. Поки лічильників немає
   * (або відмова) — смуги немає (`D15-06`), а не нулі.
   *
   * ⚠ Середня затримка старту — підказкою «у черзі», а не четвертим числом:
   * показник смуги — ціле число, а секунди з десятими в ньому збрехали б
   * округленням. `null` (за добу не стартувало нічого) — підказки немає.
   */
  const counters = useJobsSummary(mineOnly).data;
  const latency = counters?.avgStartLatencyMs;
  const stats: StatStripItems | undefined =
    counters === undefined || counters === null
      ? undefined
      : ([
          { id: 'Running', label: t('jobs.statRunning'), value: counters.running },
          {
            id: 'Queued',
            label: t('jobs.statQueued'),
            value: counters.queued,
            hint:
              latency === null || latency === undefined
                ? undefined
                : t('jobs.statLatency', { seconds: formatDecimal(String(Math.round(latency / 100) / 10)) ?? '' }),
          },
          { id: 'Failed', label: t('jobs.statFailed'), tone: 'danger', value: counters.failed24h },
        ] satisfies readonly [StatItem, StatItem, StatItem]);

  // ⚠ Типи — лише ті, що є в переліку: варіант, який нічого не покаже, — шум.
  const typeOptions: FilterOption[] = [];
  for (const job of all ?? []) {
    if (!typeOptions.some((option) => option.value === job.jobCode)) {
      typeOptions.push({ value: job.jobCode, label: jobKindLabel(job.jobCode) });
    }
  }

  // Читабельні назви — за абеткою, а не в порядку, у якому задачі зустрілись у журналі.
  typeOptions.sort((a, b) => a.label.localeCompare(b.label));

  const selectStat = (id: string | null): void => setParams({ state: id, since: id === 'Failed' ? FailedWindow : null });

  const needle = (query ?? '').trim().toLocaleLowerCase();
  const shown = all?.filter(
    (job) =>
      (needle === '' || searchText(job).includes(needle)) &&
      (type === null || job.jobCode === type) &&
      (state === null || badgeStateOf(job) === state) &&
      (state !== 'Failed' || since !== FailedWindow || isWithinLastDay(job.updatedAt)),
  );

  const summary = panel === null ? undefined : all?.find((job) => job.jobId === panel);

  // ⚠ Стан для ПІДВАЛУ шторки — з `GET /jobs/{id}` (той самий запит, що читає
  // лінивий вміст), а поки він летить — з рядка переліку. Шторку відкривають і
  // для задачі поза переліком останніх.
  const detail = useJobStatus(panel);
  const openState = detail.data?.state ?? summary?.state;
  const openBadge = detail.data ?? summary;
  const documentId = detail.data?.documentId ?? summary?.documentId ?? null;
  const resultUrl = detail.data?.resultUrl ?? summary?.resultUrl ?? null;

  // ⛔ S-2 (`D-496`): екран відкриває `System.ViewHealth`, але це право — лише перегляд. Скасувати чи повторити
  // можна власну задачу або будь-яку — з `System.RunJob`; сервер перевіряє те саме (`403` на чужу).
  const me = useSession().data;
  const hasRunJob = can(me, ForeignJobPermission);
  const ownJob = isOwnJobOf(detail.data?.createdByUserId ?? summary?.createdByUserId, me?.userId);

  const columns: readonly DataTableColumn<JobSummary>[] = [
    {
      // ⚠ Назва задачі — кнопкою шторки: клац по рядку не має клавіатурного
      // шляху. Другий рядок — документ і повідомлення сервера (уже
      // перекладене мовою читача, показується як є).
      key: 'jobCode',
      label: t('jobs.recentCode'),
      sortValue: (job) => projectRecalcTitle(job) ?? jobKindLabel(job.jobCode),
      minWidth: 200,
      render: (job) => {
        const target = [
          job.projectCode ?? '',
          // ✎ AC-7: ім'я документа (як у переліку документів), а не «Document 96».
          jobDocumentName(job) ?? '',
          // ✎ a5: дитина розкладу названа частиною перерахунку проєкту; батько — з лічильниками дітей.
          job.fanOutParentJobId === null || job.fanOutParentJobId === undefined ? '' : t('jobs.partOfProjectRecalc'),
          // ⚠ Лише батько РОЗКЛАДУ (є лічильники дітей); старий перерахунок без дітей лишає своє повідомлення.
          isProjectRecalculation(job) && job.fanOut !== null && job.fanOut !== undefined
            ? recalcProgressText(progressOf(job))
            : (job.message ?? ''),
        ]
          .filter((part) => part !== '')
          .join(' · ');

        return (
          <TwoLine
            primary={
              <UnstyledButton
                ta="left"
                fz="sm"
                fw={500}
                data-job-open={job.jobId}
                onClick={(event) => {
                  event.stopPropagation();
                  setPanel(job.jobId);
                }}
              >
                {projectRecalcTitle(job) ?? jobKindLabel(job.jobCode)}
              </UnstyledButton>
            }
            // ⛔ `X-22`: довге повідомлення (ключ експорту на 32 знаки)
            // обрізається з повним текстом у `title`, а не розсуває таблицю.
            secondary={
              target === '' ? undefined : (
                <span className="ecr-ellipsis" title={target} data-job-message="" style={{ maxWidth: 420, display: 'block' }}>
                  {target}
                </span>
              )
            }
          />
        );
      },
    },
    {
      key: 'createdByDisplayName',
      label: t('jobs.createdBy'),
      render: (job) => jobAuthor(job.createdByDisplayName),
      sortValue: (job) => jobAuthor(job.createdByDisplayName),
    },
    {
      /* ⚠ Момент СТАРТУ, не постановки: `JobProgress.Begin` перезаписує цей
         стовпець при запуску. ⛔ `Timestamp` тримає читабельний текст і рівно
         той рядок сервера в `dateTime`/`title` — для звірки з журналом. */
      key: 'startedAt',
      label: t('jobs.recentStarted'),
      render: (job) => <Timestamp value={job.startedAt} />,
    },
    {
      // ⚠ Прогрес — лише поки задача йде; провалена чи скасована каже, де
      // зупинилась. Завершена — порожньо (`D15-06`): 100 % нічого не додають.
      key: 'percent',
      label: t('jobs.progress'),
      sortable: false,
      minWidth: 120,
      render: (job) =>
        job.state === 'Running' ? (
          <Progress value={job.percent} aria-label={`${jobKindLabel(job.jobCode)} · ${t('jobs.progress')}`} />
        ) : job.state === 'Failed' || job.state === 'Cancelled' ? (
          <Text size="xs" c="dimmed">
            {t('jobs.stoppedAt', { percent: job.percent })}
          </Text>
        ) : (
          ''
        ),
    },
    {
      key: 'state',
      label: t('jobs.recentState'),
      render: (job) => (
        <Stack gap="xs">
          <StatusBadge kind="job" state={badgeStateOf(job)} />
          {/* ⚠ «Спроба N з M» — лише з другої спроби: сигнал про ретрай. */}
          <JobAttempt attempt={job.attempt} maxAttempts={job.maxAttempts} />
        </Stack>
      ),
    },
  ];

  const filtered = needle !== '' || type !== null || state !== null || projectFilter !== null || parent !== null;

  return (
    <ListPage
      header={{
        title: t('jobs.title'),
        // Пояснення сторінки ЗАМІСТЬ пояснення маршруту, а не другим рядком під ним (batch-2-a, дефект 3).
        description: t('jobs.description'),
        secondary: [
          { label: t('jobs.refresh'), onClick: () => void jobs.refetch() },
          { label: t('jobs.findById'), onClick: () => setFinding(true) },
        ],
      }}
      wrapList={(list) => (
        <ListTabs
          value={tab === StatisticsTab || tab === JobWindowsTab ? tab : 'journal'}
          // ⚠ Параметри ІНШОЇ вкладки не переносяться: фільтри журналу нічого не значать для статистики, і навпаки —
          // її період та сортування не мають «прилипнути» до журналу. `mine` спільний і лишається.
          onChange={(next) =>
            setParams(
              next === StatisticsTab || next === JobWindowsTab
                ? { tab: next, q: null, type: null, state: null, since: null, project: null, parent: null, sort: null, ...(next === JobWindowsTab ? { period: null, at: null, group: null, gsort: null } : {}) }
                : { tab: null, period: null, at: null, group: null, gsort: null },
            )
          }
          list={{ value: 'journal', label: t('jobs.tabJournal') }}
          others={[
            {
              value: StatisticsTab,
              label: t('jobs.tabStatistics'),
              content: (
                <Suspense fallback={<Text size="sm" c="dimmed">{t('common.loading')}</Text>}>
                  <JobStatisticsPanel />
                </Suspense>
              ),
            },
            {
              value: JobWindowsTab,
              label: t('jobs.tabWindows'),
              content: (
                <Suspense fallback={<Text size="sm" c="dimmed">{t('common.loading')}</Text>}>
                  <JobWindowsPanel />
                </Suspense>
              ),
            },
          ]}
        >
          {list}
        </ListTabs>
      )}
      stats={stats === undefined ? undefined : { label: t('jobs.statsLabel'), items: stats, active: state === 'Failed' && since !== FailedWindow ? null : state, onSelect: selectStat }}
      filters={
        <>
        <FilterBar
          search={{ label: t('jobs.search'), placeholder: t('jobs.searchPlaceholder') }}
          filters={[
            { id: 'type', label: t('jobs.filterType'), options: typeOptions },
            { id: 'state', label: t('jobs.filterState'), options: stateOptions() },
            {
              id: 'project',
              label: t('jobs.filterProject'),
              options: (projects.data?.items ?? []).map((p) => ({ value: String(p.id), label: p.code })),
            },
          ]}
          clearLabel={t('filters.clear')}
          right={
            /* ⚠ Підказка поруч, а не в назві: знятий прапорець показує ЧУЖІ
               задачі, і без пояснення відмова 403 у того, хто права не має,
               читається як збій екрана, а не як межа доступу. */
            /* ✎ UAT (P3): прапорець без підпису над собою — `FilterInline` (висота поля, по центру), як «Clear»;
               довга підказка — рядком ПІД фільтрами (і `aria-describedby`), а не поруч, де вона переносилась і
               зсувала прапорець нижче полів. */
            <FilterInline>
              <Checkbox
                label={t('jobs.mineOnly')}
                checked={mineOnly}
                aria-describedby="jobs-mine-only-hint"
                onChange={(event) => setMine(event.currentTarget.checked ? '1' : null)}
                data-jobs-mine-only=""
              />
            </FilterInline>
          }
        />
        <Text
          id="jobs-mine-only-hint"
          size="xs"
          c="dimmed"
          mb="md"
          // Під рядом фільтрів (той має власний `mb="md"`): підтягнути підказку до прапорця.
          mt={-10}
        >
          {/* ✎ Приймання 08.11, a5: людська назва права (`permission.System.ViewHealth`), а не сирий код. */}
          {t('jobs.mineOnlyHint', { permission: permissionLabel('System.ViewHealth') })}
        </Text>
        </>
      }
      table={
        <DataTable<JobSummary>
          columns={columns}
          rows={shown}
          rowKey={(job) => job.jobId}
          urlSortParam="sort"
          isPending={jobs.isPending}
          error={jobs.error}
          onRetry={() => void jobs.refetch()}
          emptyTitle={t('jobs.recentEmpty')}
          filtered={filtered}
          noMatchTitle={t('jobs.noMatch')}
          onClearFilters={() => setParams({ q: null, type: null, state: null, project: null, parent: null })}
          clearFiltersLabel={t('filters.clear')}
          onRowClick={(job) => setPanel(job.jobId)}
          selectedKey={panel ?? undefined}
        />
      }
      detail={
        panel === null
          ? undefined
          : {
              panelId: panel,
              title:
                summary === undefined
                  ? humanizeJobId(panel)
                  : (projectRecalcTitle(summary) ?? jobKindLabel(summary.jobCode)),
              subtitle: summary === undefined ? undefined : humanizeJobId(summary.jobId),
              badge: openBadge === undefined ? undefined : <StatusBadge kind="job" state={badgeStateOf(openBadge)} />,
              closeLabel: t('common.close'),
              size: 'lg',
              footer:
                openState === undefined ? undefined : (
                  <>
                    {documentId !== null && (
                      <Button component={Link} to={documentHrefOf(documentId)} variant="default" mr="auto">
                        {(summary === undefined ? null : jobDocumentName({ ...summary, documentId })) ??
                          t('audit.documentGone', { id: documentId })}
                      </Button>
                    )}
                    <JobResultLink resultUrl={resultUrl} />
                    {/* ⛔ Лише `Queued`/`Running`: термінальній задачі скасовувати
                        нічого, і сервер відповів би `409` (`ECR-JOB-0409`). Чужу — лише
                        з `System.RunJob` (S-2): інакше `403`. */}
                    {canCancelJob(openState, ownJob, hasRunJob) && (
                      <Button variant="outline" color="statusError" onClick={() => setConfirming({ jobId: panel })}>
                        {t('jobs.cancel')}
                      </Button>
                    )}
                    {/*
                     * ⛔ S-2 (`D-496`): `System.ViewHealth`, яке відкриває маршрут
                     * `/admin/jobs`, повтору чужої задачі вже НЕ дає — потрібне
                     * `System.RunJob`. Власність — порівнянням автора з сеансом
                     * (`isOwnJobOf`); сервер перевіряє те саме сам (`403`).
                     */}
                    <JobRetry
                      jobId={panel}
                      state={openState}
                      isOwnJob={ownJob}
                      hasRunJob={hasRunJob}
                      onRestarted={() => {
                        void queryClient.invalidateQueries({ queryKey: ['jobs'] });
                        void queryClient.invalidateQueries({ queryKey: ['jobs-summary'] });
                        void queryClient.invalidateQueries({ queryKey: ['job', panel] });
                      }}
                    />
                  </>
                ),
              children: (
                <Suspense fallback={<Text size="sm" c="dimmed">{t('common.loading')}</Text>}>
                  <JobDetailBody jobId={panel} summary={summary} />
                </Suspense>
              ),
            }
      }
    >
      {finding && (
        <Suspense fallback={null}>
          <FindJobModal
            onClose={() => setFinding(false)}
            onPick={(jobId) => {
              setFinding(false);
              setPanel(jobId);
            }}
          />
        </Suspense>
      )}

      <Modal opened={confirming !== null} onClose={() => setConfirming(null)} title={t('jobs.cancel')}>
        <Text size="sm" mb="sm">
          {t('jobs.cancelConfirm')}
        </Text>

        {confirming !== null && (
          <Text size="sm" fw={600} mb="sm">
            {humanizeJobId(confirming.jobId)}
          </Text>
        )}

        <Group justify="flex-end" mt="md">
          <Button variant="default" onClick={() => setConfirming(null)}>
            {t('common.cancel')}
          </Button>
          <Button
            color="statusError"
            loading={cancelLoading}
            onClick={() => {
              // ⛔ L9-37: спінер з'являється лише після 100 мс — до того кнопка
              // активна, і подвійний клік/Enter слав два скасування.
              if (cancel.isPending) return;
              if (confirming !== null) cancel.mutate(confirming.jobId);
            }}
          >
            {cancel.isPending ? t('jobs.cancelling') : t('jobs.cancel')}
          </Button>
        </Group>
      </Modal>
    </ListPage>
  );
}

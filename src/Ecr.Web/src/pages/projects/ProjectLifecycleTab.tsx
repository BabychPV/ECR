import { Suspense, useEffect, useRef, useState, type JSX, type ReactNode } from 'react';
import { Alert, Badge, Button, Group, Modal, Stack, Text, TextInput } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import type { CloneProjectRequest, PeriodCalendarDto, ProjectIdResponse } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { hasProjectGrant } from '@/features/documents/projectGrant';
import { useDocumentListSummary } from '@/features/documents/api';
import { useCancelJob } from '@/features/jobs/api';
import { ArchiveReadinessPanel } from '@/features/projects/ArchiveReadinessPanel';
import { archiveReadinessKey, fetchArchiveReadiness } from '@/features/projects/archiveReadinessApi';
import { ArchiveReturn } from '@/features/projects/archive/ArchiveReturn';
import {
  cancelUnarchive,
  fetchUnarchiveState,
  MaxRestoreAttempts,
  returnRuns,
  ReturnPollMs,
  unarchiveStateKey,
} from '@/features/projects/archive/unarchiveApi';
import { noteProject, projectsQuery } from '@/features/projects/allProjects';
import { MountedLazyConfirmModal } from '@/features/projects/lazyPeriodsDialogs';
import { projectTabPath } from '@/features/projects/projectPaths';
import { useDeleteProject } from '@/features/projects/deleteProject';
import { PurgeProjectModal } from '@/features/projects/PurgeProjectModal';
import { DocumentAccessModeRow } from '@/features/projects/DocumentAccessModeRow';
import { NextYearPanel } from '@/features/projects/NextYearPanel';
import { archiveBlock, calendarYears, deleteAllowed, monthList, type ArchiveBlock } from '@/features/projects/projectYear';
import { t } from '@/shared/i18n';
import { can, MeQueryKey, useSession } from '@/shared/session/useSession';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showApiError, showDone } from '@/shared/ui/notify';
import { statusKey } from '@/shared/ui/StatusBadge';
import './projects.css';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/* ✎ P8b: діалог «Повернути з архіву» (з полем дати) — за `import()` (бюджет маршруту `D-132`): потрібен лише після кліку. */
const UnarchiveDialog = lazyPart(async () => ({
  default: (await import('@/features/projects/archive/UnarchiveDialog')).UnarchiveDialog,
}), DialogNotLoaded);

/**
 * Документів у проєкті за його роки (зведення сервера за рік — та сама межа видимості, що й перелік).
 *
 * ⛔ ✎ B147 (B75): документи «без погодження» сервер у п'ять чисел стану НЕ кладе — без `noApproval` проєкт, де всі
 * документи такі, читався б «0 документів», і видалення чернетки стало б доступним.
 */
export function documentTotal(summary: {
  readonly draft: number;
  readonly partlySubmitted: number;
  readonly submitted: number;
  readonly approved: number;
  readonly rejected: number;
  readonly noApproval?: number | undefined;
}): number {
  return (
    summary.draft +
    summary.partlySubmitted +
    summary.submitted +
    summary.approved +
    summary.rejected +
    (summary.noApproval ?? 0)
  );
}

/** Причина недоступності архівації — видимим текстом (рядок c3). */
export function archiveReason(block: ArchiveBlock, periodKind?: string): string {
  switch (block.kind) {
    case 'archived':
      return t('projects.lifecycle.archive.already');
    case 'notActive':
      return t('projects.lifecycle.archive.notActive', { status: t(statusKey('project', block.status)) });
    case 'openMonths':
      return t('projects.lifecycle.archive.openMonths', { months: monthList(block.months, periodKind) });
    default:
      return t('projects.lifecycle.unknown');
  }
}

/** Причина недоступності активації (рядок c4: причина видна, а не лише сіра кнопка). */
export function activateReason(status: string): string | null {
  if (status === 'Draft') return null;

  return status === 'Active' ? t('projects.lifecycle.activate.already') : t('projects.lifecycle.activate.archived');
}

/** Рядок дії: кнопка з повною назвою + опис; недоступна — причина видимим текстом під описом (c1–c4). */
function ActionRow({
  id,
  button,
  description,
  reason,
}: {
  readonly id: string;
  readonly button: (describedBy: string) => ReactNode;
  readonly description: string;
  readonly reason: string | null;
}): JSX.Element {
  const describedBy = `lifecycle-${id}-desc`;

  return (
    <div className="ecr-lifecycle-row" data-lifecycle-action={id}>
      {button(describedBy)}
      <Stack gap="xs" id={describedBy}>
        <Text size="sm">{description}</Text>
        {reason === null ? (
          <Text size="xs" c="dimmed">
            {t('projects.lifecycle.available')}
          </Text>
        ) : (
          <Text size="sm" fw={500} c="statusWarning" data-lifecycle-reason={id}>
            {reason}
          </Text>
        )}
      </Stack>
    </div>
  );
}

/**
 * ✎ Projects (макет 08.11, рядки f6, c1–c4): життєвий цикл проєкту — Activate, Clone, Archive і Delete draft (видалення —
 * `DELETE /api/v1/projects/{id}` lane A, лише чернетка без документів, з набором коду проєкту). Кожна дія — повна назва й рядок опису; недоступна — причина видимим текстом під нею.
 *
 * ⛔ `F-19`: право каже, ЩО можна, грант Manage — НАД ЧИМ; без обох кнопка обіцяла б 403.
 * ⛔ Архівація: лише активний і лише коли всі місяці заблоковані (`D-123`); невідомий календар — заборона.
 */
export function ProjectLifecycleTab({ projectId }: { readonly projectId: number }): JSX.Element | null {
  const session = useSession();
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const projects = useQuery({ ...projectsQuery });
  const project = projects.data?.items.find((item) => item.id === projectId);
  const calendar = useQuery({
    queryKey: ['periods', projectId],
    queryFn: () => apiFetch<PeriodCalendarDto>(`/api/v1/projects/${String(projectId)}/periods`),
  });
  const year = calendarYears(calendar.data).at(-1) ?? null;
  // ✎ project-window (етап 7, §10.1): подані, але не погоджені аркуші блокують кнопку — причина видима заздалегідь, а не
  // лише відмовою сервера. Запит — лише для активного проєкту; 403 (не бачить усіх документів) — без причини, як доти.
  const activeProject = projects.data?.items.find((item) => item.id === projectId)?.status === 'Active';
  const readiness = useQuery({
    queryKey: archiveReadinessKey(projectId),
    queryFn: () => fetchArchiveReadiness(projectId),
    enabled: activeProject,
    retry: false,
  });
  // ✎ project-window (етап 7, порція 2, P8b): поставлене нічне повернення з архіву — лише для заархівованого проєкту й
  // керівника (сервер: `Project.Manage` + грант Manage); 403 — без позначки.
  const archivedProject = project?.status === 'Archived';
  const managesProject = can(session.data, 'Project.Manage') && hasProjectGrant(session.data ?? undefined, projectId, 'Manage');
  const unarchiveState = useQuery({
    queryKey: unarchiveStateKey(projectId),
    queryFn: () => fetchUnarchiveState(projectId),
    enabled: archivedProject && managesProject,
    // H14: a return that runs as a job is followed to its end.
    refetchInterval: (query) => (returnRuns(query.state.data?.return) ? ReturnPollMs : false),
    retry: false,
  });
  const summary = useDocumentListSummary(null, undefined, projectId, year);
  const documents = summary.data === undefined ? null : documentTotal(summary.data);

  const [confirmingActivate, setConfirmingActivate] = useState(false);
  const [archiving, setArchiving] = useState(false);
  const [cloning, setCloning] = useState(false);
  const [cloneCode, setCloneCode] = useState('');
  const [deleting, setDeleting] = useState(false);
  const [deleteCode, setDeleteCode] = useState('');
  // ✎ 25.11: видалення проєкту з усіма даними — лише `Project.DeleteWithData` (SystemAdministrator).
  const [purging, setPurging] = useState(false);
  // ✎ P8b: діалог монтується з першим відкриттям і лишається (повторне відкриття — без миготіння чанка).
  const [unarchiveAsked, setUnarchiveAsked] = useState(false);
  const [unarchiving, setUnarchiving] = useState(false);
  // ✎ archive-tails: «Скасувати повернення» — з підтвердженням.
  const [cancellingUnarchive, setCancellingUnarchive] = useState(false);
  // H14: stopping a return that runs as a job is asked first.
  const [askingStop, setAskingStop] = useState(false);

  const shown = useRef(true);
  useEffect(() => {
    shown.current = true;
    return () => {
      shown.current = false;
    };
  }, []);

  // F318: the button that opened the dialog is off after the answer and cannot take the focus back: then the progress takes it, or the actions.
  const actions = useRef<HTMLDivElement>(null);
  const dialogOpen = archiving || unarchiving || cloning;
  const hadDialog = useRef(false);
  useEffect(() => {
    const closed = hadDialog.current && !dialogOpen;
    hadDialog.current = dialogOpen;
    if (!closed) return undefined;
    // After Mantine has tried to give it back (10 ms).
    const timer = window.setTimeout(() => {
      const at = document.activeElement;
      if (at !== null && at !== document.body && at.closest('[role="dialog"]') === null && !at.matches(':disabled')) return;
      (document.querySelector<HTMLElement>('[data-unarchive-return]') ?? actions.current)?.focus({ preventScroll: true });
    }, 50);
    return () => window.clearTimeout(timer);
  }, [dialogOpen]);

  const refresh = async (): Promise<void> => {
    await queryClient.invalidateQueries({ queryKey: projectsQuery.queryKey });
    await queryClient.invalidateQueries({ queryKey: ['periods', projectId] });
    // ✎ §8.5: активація чернетки наступного року знімає попередження і змінює стан сусіда в блоці «Next year».
    await queryClient.invalidateQueries({ queryKey: ['project-rollover'] });
    // ✎ етап 6: активація чи архівація прибирає завдання проєкту з «Моїх завдань».
    void queryClient.invalidateQueries({ queryKey: ['project-tasks'] });
    // ⚠ Сторінка документа бере статус проєкту з `['document', id, …]` (PSS-19a), а staleTime глобальний (30 с):
    // без цього після архівації документ ще до 30 с без банера, з увімкненими діями.
    await queryClient.invalidateQueries({ queryKey: ['document'] });
    await queryClient.invalidateQueries({ queryKey: archiveReadinessKey(projectId) });
  };

  const activate = useMutation({
    mutationFn: () => apiFetch(`/api/v1/projects/${String(projectId)}/activate`, { method: 'POST' }),
    onSuccess: async () => {
      await refresh();
      showDone(t('periods.activated'));
    },
    onError: showApiError,
  });

  const archive = useMutation({
    mutationFn: () => apiFetch(`/api/v1/projects/${String(projectId)}/archive`, { method: 'POST' }),
    onSuccess: async () => {
      // F318: closed on the answer; the page says "archived" from it, so nobody archives a second time while it is read again.
      noteProject(queryClient, projectId, { status: 'Archived' });
      setArchiving(false);
      showDone(t('periods.archived'));
      await refresh();
    },
    onError: showApiError,
  });

  // ⚠ Клон копіює довідники, налаштування і склад аркушів; ДАНІ — ні (`ФВ-1.3`). Новий — чернетка, далі Templates (✎ 24.11).
  const clone = useMutation({
    mutationFn: () =>
      apiFetch<ProjectIdResponse>(`/api/v1/projects/${String(projectId)}/clone`, {
        method: 'POST',
        body: JSON.stringify({ code: cloneCode.trim() } satisfies CloneProjectRequest),
      }),
    onSuccess: async (result) => {
      // ⚠ fx-activate-after-clone: грант Manage на НОВИЙ проєкт приходить лише з /me; staleTime профілю 30 с (#1157) без цього лишав
      // вкладку Lifecycle клону з вимкненою Activate («немає права»).
      // F318: the dialog is closed at once, the button of the page is busy until the clone can be opened.
      setCloning(false);
      setCloneCode('');
      showDone(t('periods.cloned'));
      await Promise.all([queryClient.invalidateQueries({ queryKey: MeQueryKey }), refresh()]);
      // Whoever has left the page meanwhile is not taken away from where he is.
      if (!shown.current) return;
      void navigate(projectTabPath(result.projectId, 'templates'));
    },
    onError: showApiError,
  });

  const cancelRestore = useMutation({
    mutationFn: () => cancelUnarchive(projectId),
    onSuccess: async () => {
      setCancellingUnarchive(false);
      await queryClient.invalidateQueries({ queryKey: unarchiveStateKey(projectId) });
      showDone(t('projects.unarchiveCancel.done'));
    },
    onError: async (error) => {
      setCancellingUnarchive(false);
      // Стан міг змінитися (уже скасовано, ніч почалась) — позначку перечитати.
      await queryClient.invalidateQueries({ queryKey: unarchiveStateKey(projectId) });
      showApiError(error);
    },
  });

  // A request, not an end: the state says when the return has stopped, or that it was over before.
  const stopReturn = useCancelJob();
  const askStop = async (jobId: string): Promise<void> => {
    await stopReturn.mutateAsync(jobId).catch(() => undefined);
    setAskingStop(false);
    await queryClient.invalidateQueries({ queryKey: unarchiveStateKey(projectId) });
  };

  // ФВ-14.26: спінер — лише коли дія триває довше за поріг (`usePendingLoading`), а не з першого кадру.
  const activating = usePendingLoading(activate.isPending);
  const cloningBusy = usePendingLoading(clone.isPending);
  const archivingBusy = usePendingLoading(archive.isPending);

  // c1 (lane A: `DELETE /api/v1/projects/{id}`): після видалення — перелік проєктів і тост.
  const deletedCode = project?.code ?? '';
  const remove = useDeleteProject(() => {
    setDeleting(false);
    showDone(t('projects.deleted', { code: deletedCode }));
    void navigate('/projects');
  });
  const deletingBusy = usePendingLoading(remove.isPending);
  useEffect(() => {
    if (remove.error !== null) showApiError(remove.error);
  }, [remove.error]);

  if (project === undefined) return null;

  const manages = managesProject;
  const noRight = manages ? null : t('projects.lifecycle.noRight');
  const purges = can(session.data, 'Project.DeleteWithData');
  const activateWhy = noRight ?? activateReason(project.status);
  const block = archiveBlock(project, calendar.data);
  const submittedNotApproved = readiness.data?.submittedNotApprovedTotal ?? 0;
  const archiveWhy =
    noRight ??
    (block === null
      ? submittedNotApproved > 0
        ? t('projects.lifecycle.archive.submittedNotApproved', { count: submittedNotApproved })
        : null
      : archiveReason(block, project.periodKind));
  // ✎ P8b (§10.5): «Повернути з архіву» — рядок бачить лише носій `Project.Unarchive` (нікому автоматично — П7) і лише
  // для заархівованого проєкту; решта перевірок сервера — видимою причиною.
  const unarchives = can(session.data, 'Project.Unarchive') && project.status === 'Archived';
  // The answer about a return stays in the cache when the list already says that the project is open: then nothing is being returned.
  const pending = archivedProject ? (unarchiveState.data?.pending ?? null) : null;
  const returning = archivedProject ? (unarchiveState.data?.return ?? null) : null;
  const unarchiveWhy =
    noRight ??
    (returnRuns(returning)
      ? t('projects.unarchiveReturn.runningReason')
      : pending === null
        ? null
        : t('projects.unarchive.pendingReason'));
  // c1/c2: лише чернетка без документів; кількість невідома — заборона з причиною «перевіряємо», а не дозвіл.
  const deleteWhy =
    noRight ??
    (deleteAllowed(project, documents)
      ? null
      : documents === null
        ? t('projects.lifecycle.unknown')
        : t('projects.lifecycle.delete.notAllowed', {
            status: t(statusKey('project', project.status)),
            count: documents,
          }));

  // F318: a reading after an action that failed: the page keeps the old state, so it says so.
  const stale = [projects, calendar, unarchiveState].find((query) => query.isRefetchError);

  return (
    <>
      {stale !== undefined && (
        <Stack gap="xs" mb="sm" data-lifecycle-stale="">
          <Text size="sm">{t('projects.lifecycle.notReadAgain')}</Text>
          <ErrorAlert error={stale.error} onRetry={() => void refresh()} />
        </Stack>
      )}
      {/* ✎ b29 AC-5: видалення проєкту обірвалось — видно всім, хто відкрив проєкт; продовжити може лише носій права. */}
      {project.purgeIncomplete != null && (
        <Alert color="statusError" mb="sm" data-purge-incomplete-banner="">
          {t('projects.purge.incomplete', { deleted: project.purgeIncomplete.deleted, total: project.purgeIncomplete.total })}
        </Alert>
      )}
      {pending !== null && (
        <Group gap="xs" mb="sm" data-unarchive-pending={pending.year}>
          <Badge color="statusInfo" variant="light">
            {/* ✎ restore-retry: після технічного збою сервер лишає запит у черзі — наступна ніч уже повторна спроба. */}
            {pending.attempts > 0
              ? t('projects.unarchiveRetry.pending', { attempt: pending.attempts + 1, max: MaxRestoreAttempts })
              : t('projects.unarchive.pending')}
          </Badge>
          <Text size="sm" c="dimmed">
            {t('projects.unarchive.pendingHint', { year: pending.year })}
          </Text>
          {/* ✎ archive-tails: скасувати може той, хто може й поставити (`Project.Unarchive`); решту перевіряє сервер. */}
          {unarchives && (
            <Button size="xs" variant="subtle" color="statusError" onClick={() => setCancellingUnarchive(true)} data-unarchive-cancel="">
              {t('projects.unarchiveCancel.action')}
            </Button>
          )}
        </Group>
      )}
      <ArchiveReturn
        current={returning}
        stopping={stopReturn.isSuccess && stopReturn.variables === returning?.jobId}
        onStop={() => setAskingStop(true)}
        onEnded={(opened) => {
          void refresh();
          if (opened && pending === null) showDone(t('projects.unarchive.done', { code: project.code }));
        }}
      />
      <div
        ref={actions}
        tabIndex={-1}
        role="group"
        aria-label={t('projects.tab.lifecycle')}
        className="ecr-lifecycle"
        data-project-lifecycle=""
      >
        <ActionRow
          id="activate"
          description={t('projects.lifecycle.activate.desc')}
          reason={activateWhy}
          button={(describedBy) => (
            <Button
              disabled={activateWhy !== null}
              loading={activating}
              onClick={() => setConfirmingActivate(true)}
              aria-describedby={describedBy}
            >
              {t('projects.lifecycle.activate')}
            </Button>
          )}
        />
        <ActionRow
          id="clone"
          description={t('projects.lifecycle.clone.desc')}
          reason={noRight}
          button={(describedBy) => (
            <Button
              variant="default"
              disabled={noRight !== null}
              loading={clone.isPending && !cloning}
              onClick={() => setCloning(true)}
              aria-describedby={describedBy}
            >
              {t('projects.lifecycle.clone')}
            </Button>
          )}
        />
        <ActionRow
          id="archive"
          description={t('projects.lifecycle.archive.desc')}
          reason={archiveWhy}
          button={(describedBy) => (
            <Button
              variant="outline"
              color="statusError"
              disabled={archiveWhy !== null}
              onClick={() => setArchiving(true)}
              aria-describedby={describedBy}
            >
              {t('projects.lifecycle.archive')}
            </Button>
          )}
        />
        <ActionRow
          id="delete"
          description={t('projects.lifecycle.delete.desc')}
          reason={deleteWhy}
          button={(describedBy) => (
            <Button
              color="statusError"
              disabled={deleteWhy !== null}
              onClick={() => {
                setDeleteCode('');
                setDeleting(true);
              }}
              aria-describedby={describedBy}
            >
              {t('projects.lifecycle.delete')}
            </Button>
          )}
        />
        {unarchives && (
          <ActionRow
            id="unarchive"
            description={t('projects.unarchive.desc')}
            reason={unarchiveWhy}
            button={(describedBy) => (
              <Button
                variant="outline"
                color="statusWarning"
                disabled={unarchiveWhy !== null}
                onClick={() => {
                  setUnarchiveAsked(true);
                  setUnarchiving(true);
                }}
                aria-describedby={describedBy}
              >
                {t('projects.unarchive.action')}
              </Button>
            )}
          />
        )}
        <DocumentAccessModeRow
          projectId={projectId}
          periodKind={project.periodKind}
          mode={project.documentAccessMode ?? 'Legacy'}
          canChange={manages && project.status !== 'Archived' && can(session.data, 'Security.ManageRoles')}
        />
        {purges && (
          <ActionRow
            id="purge"
            description={t('projects.lifecycle.purge.desc')}
            reason={null}
            button={(describedBy) => (
              <Button variant="outline" color="statusError" onClick={() => setPurging(true)} aria-describedby={describedBy}>
                {project.purgeIncomplete == null ? t('projects.lifecycle.purge') : t('projects.lifecycle.purge.continue')}
              </Button>
            )}
          />
        )}
      </div>
      {unarchives && unarchiveAsked && (
        <Suspense fallback={null}>
          <UnarchiveDialog opened={unarchiving} onClose={() => setUnarchiving(false)} project={project} year={year} />
        </Suspense>
      )}
      {purges && (
        <PurgeProjectModal
          projectId={projectId}
          code={project.code}
          periodKind={project.periodKind}
          opened={purging}
          onClose={() => setPurging(false)}
          onDeleted={() => {
            setPurging(false);
            showDone(t('projects.purged', { code: project.code }));
            void navigate('/projects');
          }}
        />
      )}
      {documents !== null && (
        <Text size="xs" c="dimmed" mt="xs" data-project-documents={documents}>
          {t('projects.lifecycle.documents', { count: documents })}
        </Text>
      )}
      {/* ✎ project-window (етап 7, §10.1–10.2): готовність року і «не подається» — для активного проєкту й керівника. */}
      {manages && project.status === 'Active' && <ArchiveReadinessPanel projectId={projectId} periodKind={project.periodKind} />}

      {/* ✎ project-window (етап 5, §8.5): попередній / наступний рік, дія «створити проєкт наступного року». */}
      <NextYearPanel projectId={projectId} projectStatus={project.status} canManage={manages} />

      {/* c1: видалення чернетки — лише після набору коду проєкту; незворотне, сервер пише запис аудиту. */}
      <Modal opened={deleting} onClose={() => setDeleting(false)} title={t('projects.delete.title', { code: project.code })}>
        <Stack gap="xs">
          <Text size="sm" c="statusError">
            {t('projects.delete.consequence', { code: project.code })}
          </Text>
          <Text size="sm" c="dimmed">
            {t('projects.delete.noData')}
          </Text>
          <Text size="sm" c="dimmed">
            {t('projects.delete.audit')}
          </Text>
          <TextInput
            label={t('projects.delete.typeCode', { code: project.code })}
            value={deleteCode}
            onChange={(event) => setDeleteCode(event.currentTarget.value)}
            autoComplete="off"
            spellCheck={false}
            ff="monospace"
            data-autofocus
          />
        </Stack>
        <Group justify="flex-end" mt="md">
          <Button variant="default" onClick={() => setDeleting(false)}>
            {t('common.cancel')}
          </Button>
          <Button
            color="statusError"
            disabled={deleteCode !== project.code}
            loading={deletingBusy}
            onClick={() => remove.mutate(projectId)}
          >
            {t('projects.delete.confirm')}
          </Button>
        </Group>
      </Modal>

      <MountedLazyConfirmModal
        opened={cancellingUnarchive}
        title={t('projects.unarchiveCancel.title', { code: project.code })}
        text={t('projects.unarchiveCancel.text')}
        verb={t('projects.unarchiveCancel.action')}
        danger={false}
        isPending={cancelRestore.isPending}
        onConfirm={() => {
          if (!cancelRestore.isPending) cancelRestore.mutate();
        }}
        onClose={() => setCancellingUnarchive(false)}
      />

      <MountedLazyConfirmModal
        opened={askingStop && returning?.mayStop === true}
        title={t('projects.unarchiveReturn.stopTitle', { code: project.code })}
        text={t('projects.unarchiveReturn.stopText')}
        verb={t('projects.unarchiveReturn.stop')}
        danger={false}
        isPending={stopReturn.isPending}
        onConfirm={() => {
          if (returning !== null && !stopReturn.isPending) void askStop(returning.jobId);
        }}
        onClose={() => setAskingStop(false)}
      />

      <MountedLazyConfirmModal
        opened={confirmingActivate}
        title={t('periods.activateTitle', { code: project.code })}
        text={t('periods.activateConfirm')}
        verb={t('periods.activate')}
        danger={false}
        isPending={activate.isPending}
        onConfirm={() => {
          activate.mutate();
          setConfirmingActivate(false);
        }}
        onClose={() => setConfirmingActivate(false)}
      />

      <Modal opened={cloning} onClose={() => setCloning(false)} title={t('periods.clone')}>
        <Text size="sm" mb="sm">
          {t('periods.cloneHint')}
        </Text>
        <TextInput
          label={t('periods.code')}
          value={cloneCode}
          onChange={(event) => setCloneCode(event.currentTarget.value)}
          data-autofocus
        />
        <Group justify="flex-end" mt="md">
          <Button variant="default" onClick={() => setCloning(false)}>
            {t('common.cancel')}
          </Button>
          <Button disabled={cloneCode.trim().length === 0} loading={cloningBusy} onClick={() => clone.mutate()}>
            {t('periods.clone')}
          </Button>
        </Group>
      </Modal>

      <Modal opened={archiving} onClose={() => setArchiving(false)} title={t('periods.archive')}>
        <Text size="sm" mb="sm">
          {t('periods.archiveConfirm')}
        </Text>
        {block !== null && (
          <Alert color="statusWarning" variant="light" mb="sm">
            {archiveReason(block, project.periodKind)}
          </Alert>
        )}
        <Group justify="flex-end" mt="md">
          <Button variant="default" onClick={() => setArchiving(false)}>
            {t('common.cancel')}
          </Button>
          <Button color="statusError" loading={archivingBusy} disabled={archiveWhy !== null} onClick={() => archive.mutate()}>
            {t('periods.archive')}
          </Button>
        </Group>
      </Modal>
    </>
  );
}

import { useState, type JSX } from 'react';
import { Alert, Anchor, Badge, Button, Group, List, Stack, Text, TextInput, Title } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { MeQueryKey } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { DialogFooter, DisabledReason, FormModal } from '@/shared/ui/FormModal';
import { KeyValue } from '@/shared/ui/KeyValue';
import { showDone } from '@/shared/ui/notify';
import { Timestamp } from '@/shared/ui/Timestamp';
import { projectsQuery } from './allProjects';
import { projectTabPath } from './projectPaths';
import {
  createNextYearProject,
  fetchProjectRollover,
  projectRolloverKey,
  rolloverMessageText,
  type ProjectRolloverCopySummary,
  type ProjectRolloverNeighbour,
  type ProjectRolloverView,
} from './rolloverApi';

/**
 * Текст попередження перед активацією — коди `activationWarnings` (`ProjectRolloverHandlers.Warning*`); невідомий код
 * (новіший сервер) — як є, щоб не зникав мовчки.
 */
export function activationWarningText(code: string): string {
  switch (code) {
    case 'noTemplates':
      return t('projects.rollover.warning.noTemplates');
    case 'noRoutes':
      return t('projects.rollover.warning.noRoutes');
    case 'streamBindingsMissing':
      return t('projects.rollover.warning.streamBindingsMissing');
    case 'yearSourcesMissing':
      return t('projects.rollover.warning.yearSourcesMissing');
    default:
      return code;
  }
}

/** Стан сусіднього проєкту — ключами-літералами (`status.project.*`, ті самі рядки, що в `StatusBadge`). */
function projectStatusText(status: ProjectRolloverNeighbour['status']): string {
  switch (status) {
    case 'Draft':
      return t('status.project.Draft');
    case 'Active':
      return t('status.project.Active');
    default:
      return t('status.project.Archived');
  }
}

/** Сусідній рік — посилання на вкладку Lifecycle того проєкту і його стан. */
function NeighbourLink({ neighbour }: { readonly neighbour: ProjectRolloverNeighbour }): JSX.Element {
  return (
    <Group gap="xs" wrap="wrap">
      <Anchor component={Link} to={projectTabPath(neighbour.projectId, 'lifecycle')} ff="monospace">
        {neighbour.code}
      </Anchor>
      <Text span size="sm" c="dimmed">
        {projectStatusText(neighbour.status)}
      </Text>
    </Group>
  );
}

/** Стан наступного року, коли посилання на наступника немає. */
function missingSuccessorText(view: ProjectRolloverView): string {
  switch (view.status) {
    case 'Created':
      return t('projects.rollover.hiddenSuccessor');
    case 'DeletedByUser':
      return t('projects.rollover.status.DeletedByUser');
    case 'ManualExists':
      return t('projects.rollover.status.ManualExists', { year: view.targetYear ?? '' });
    case 'Skipped':
      return t('projects.rollover.status.Skipped');
    case 'Failed':
      return t('projects.rollover.status.Failed');
    default:
      return t('projects.rollover.notCreated');
  }
}

/** Результат дії «створити»: що перенесено і що ні — лічильники з відповіді сервера (`copied`). */
function CreateResult({ code, copied }: { readonly code: string; readonly copied: ProjectRolloverCopySummary }): JSX.Element {
  const skipped = copied.streamBindingsSkipped + copied.sourceProjectsSkipped;

  return (
    <Alert color="statusSuccess" variant="light" title={t('projects.rollover.result.title', { code })} data-rollover-result="">
      <List size="sm" data-rollover-copied="">
        <List.Item>{t('projects.rollover.result.templates', { count: copied.templates })}</List.Item>
        <List.Item>{t('projects.rollover.result.routes', { count: copied.routes })}</List.Item>
        <List.Item>{t('projects.rollover.result.grants', { count: copied.grants })}</List.Item>
        <List.Item>{t('projects.rollover.result.roleScopes', { count: copied.roleScopes })}</List.Item>
        <List.Item>{t('projects.rollover.result.streamBindings', { count: copied.streamBindings })}</List.Item>
        <List.Item>{t('projects.rollover.result.sourceProjects', { count: copied.sourceProjects })}</List.Item>
      </List>
      {skipped === 0 ? (
        <Text size="sm" mt="xs" data-rollover-skipped="none">
          {t('projects.rollover.result.nothingSkipped')}
        </Text>
      ) : (
        <Stack gap="xs" mt="xs" data-rollover-skipped="">
          <Text size="sm" fw={600} c="statusWarning">
            {t('projects.rollover.result.skippedTitle')}
          </Text>
          <List size="sm">
            {copied.streamBindingsSkipped > 0 && (
              <List.Item>{t('projects.rollover.result.streamBindingsSkipped', { count: copied.streamBindingsSkipped })}</List.Item>
            )}
            {copied.sourceProjectsSkipped > 0 && (
              <List.Item>{t('projects.rollover.result.sourceProjectsSkipped', { count: copied.sourceProjectsSkipped })}</List.Item>
            )}
          </List>
        </Stack>
      )}
    </Alert>
  );
}

/** Підтвердження створення: що переноситься і код нового проєкту (запропонований сервером, можна змінити). */
function CreateDialog({
  opened,
  onClose,
  projectId,
  view,
  onCreated,
}: {
  readonly opened: boolean;
  readonly onClose: () => void;
  readonly projectId: number;
  readonly view: ProjectRolloverView;
  readonly onCreated: (result: ProjectRolloverView) => void;
}): JSX.Element {
  const [code, setCode] = useState(view.suggestedCode ?? '');
  const create = useMutation({
    // Відмову (код зайнятий, наступник уже є) показує банер діалогу — глобальний тост її не дублює.
    meta: { handled: true },
    mutationFn: () => createNextYearProject(projectId, code.trim()),
    onSuccess: onCreated,
  });
  const creating = usePendingLoading(create.isPending);
  const year = view.targetYear ?? '';
  const reason = code.trim().length === 0 ? t('projects.rollover.codeNeeded') : null;

  return (
    <FormModal opened={opened} onClose={onClose} title={t('projects.rollover.createTitle', { year })} dirty={code !== (view.suggestedCode ?? '')}>
      <Stack gap="sm" data-rollover-create-dialog="">
        <Text size="sm">{t('projects.rollover.createDesc', { year })}</Text>
        <Text size="sm" c="dimmed">
          {t('projects.rollover.createNotCopied')}
        </Text>
        <TextInput
          label={t('projects.rollover.code')}
          description={t('projects.rollover.codeHint', { year })}
          value={code}
          onChange={(event) => setCode(event.currentTarget.value)}
          autoComplete="off"
          spellCheck={false}
          ff="monospace"
          data-autofocus
        />
        {create.error !== null && <ErrorAlert error={create.error} />}
        <DialogFooter wrap="nowrap">
          <Button variant="default" onClick={onClose}>
            {t('common.cancel')}
          </Button>
          <DisabledReason reason={reason}>
            <Button
              disabled={reason !== null}
              loading={creating}
              data-dialog-primary
              onClick={() => {
                // ⛔ B149 (KIT §6.9): кнопка закритого `Modal` нічого не створює; і один запит за раз.
                if (!opened || create.isPending || reason !== null) return;
                create.mutate();
              }}
            >
              {t('projects.rollover.createConfirm')}
            </Button>
          </DisabledReason>
        </DialogFooter>
      </Stack>
    </FormModal>
  );
}

/** Вміст блоку, коли стан прочитано. */
function NextYearBody({
  projectId,
  projectStatus,
  view,
}: {
  readonly projectId: number;
  readonly projectStatus: string;
  readonly view: ProjectRolloverView;
}): JSX.Element {
  const queryClient = useQueryClient();
  // Діалог монтується з першим відкриттям; повторне відкриття бере свіжий запропонований код.
  const [dialogKey, setDialogKey] = useState(0);
  const [opened, setOpened] = useState(false);
  const [result, setResult] = useState<{ code: string; copied: ProjectRolloverCopySummary } | null>(null);

  const successor = view.successor;
  const messageText = rolloverMessageText(view);
  const warnings = view.activationWarnings;

  const created = async (next: ProjectRolloverView): Promise<void> => {
    queryClient.setQueryData(projectRolloverKey(projectId), next);
    setOpened(false);
    const code = next.successor?.code ?? '';
    if (next.copied != null) setResult({ code, copied: next.copied });
    showDone(t('projects.rollover.created', { code }));
    // ⚠ Як після клону: грант Manage на НОВИЙ проєкт приходить лише з /me; перелік проєктів — новий рядок.
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: MeQueryKey }),
      queryClient.invalidateQueries({ queryKey: projectsQuery.queryKey }),
    ]);
  };

  return (
    <Stack gap="xs">
      <KeyValue
        wide
        items={[
          {
            label: t('projects.rollover.previous'),
            value:
              view.predecessor === null ? t('projects.rollover.none') : <NeighbourLink neighbour={view.predecessor} />,
          },
          {
            label: t('projects.rollover.next'),
            value: successor === null ? missingSuccessorText(view) : <NeighbourLink neighbour={successor} />,
          },
          ...(view.status === 'Created' && view.createdAt !== null
            ? [
                {
                  label: t('projects.rollover.createdAt'),
                  value: (
                    <Group gap="xs" wrap="wrap">
                      <Timestamp value={view.createdAt} />
                      {view.createdAutomatically ? (
                        <Badge size="sm" variant="light" color="gray" style={{ width: 'max-content' }} data-rollover-auto="">
                          {t('projects.rollover.createdAuto')}
                        </Badge>
                      ) : (
                        <Text span size="sm" c="dimmed">
                          {t('projects.rollover.createdByUser')}
                        </Text>
                      )}
                    </Group>
                  ),
                },
              ]
            : []),
          ...(view.activatedAt === null
            ? []
            : [{ label: t('projects.rollover.activatedAt'), value: <Timestamp value={view.activatedAt} /> }]),
          ...(messageText === null || messageText === ''
            ? []
            : [{ label: t('projects.rollover.details'), value: messageText }]),
        ]}
      />

      {/* Чернетка наступника ще не діє: активують її на ЇЇ вкладці Lifecycle (дія «Activate» з підтвердженням). */}
      {successor?.status === 'Draft' && (
        <Group gap="sm" wrap="wrap" data-rollover-successor-draft="">
          <Text size="sm">{t('projects.rollover.draftHint', { code: successor.code })}</Text>
          <Button
            component={Link}
            to={projectTabPath(successor.projectId, 'lifecycle')}
            variant="default"
            size="xs"
          >
            {t('projects.rollover.goActivate', { code: successor.code })}
          </Button>
        </Group>
      )}

      {/* Цей проєкт — чернетка наступного року: активація — дія «Activate» цієї ж вкладки. */}
      {projectStatus === 'Draft' && view.predecessor !== null && (
        <Text size="sm" data-rollover-this-draft="">
          {t('projects.rollover.thisDraft')}
        </Text>
      )}

      {warnings.length > 0 && (
        <Alert color="statusWarning" variant="light" title={t('projects.rollover.warnings.title')} data-rollover-warnings="">
          <List size="sm">
            {warnings.map((code) => (
              <List.Item key={code}>{activationWarningText(code)}</List.Item>
            ))}
          </List>
          <Text size="xs" c="dimmed" mt="xs">
            {t('projects.rollover.warnings.note')}
          </Text>
        </Alert>
      )}

      {view.eligible ? (
        successor === null && (
          <Text size="sm" c="dimmed" data-rollover-auto-state={view.effectiveRolloverEnabled ? 'on' : 'off'}>
            {view.effectiveRolloverEnabled
              ? t('projects.rollover.autoOn', { days: view.effectiveRolloverLeadDays })
              : t('projects.rollover.autoOff')}
          </Text>
        )
      ) : (
        <Text size="sm" c="dimmed" data-rollover-not-eligible="">
          {t('projects.rollover.notEligible')}
        </Text>
      )}

      {result !== null && <CreateResult code={result.code} copied={result.copied} />}

      {view.canCreate && (
        <Group gap="md" wrap="wrap" align="center" data-rollover-create="">
          <Button
            variant="default"
            aria-describedby={`rollover-create-${String(projectId)}-desc`}
            onClick={() => {
              setDialogKey((key) => key + 1);
              setOpened(true);
            }}
          >
            {t('projects.rollover.create')}
          </Button>
          <Text size="sm" c="dimmed" id={`rollover-create-${String(projectId)}-desc`} maw={560}>
            {t('projects.rollover.createDesc', { year: view.targetYear ?? '' })}
          </Text>
        </Group>
      )}

      {dialogKey > 0 && (
        <CreateDialog
          key={dialogKey}
          opened={opened}
          onClose={() => setOpened(false)}
          projectId={projectId}
          view={view}
          onCreated={(next) => void created(next)}
        />
      )}
    </Stack>
  );
}

/**
 * ✎ project-window (етап 5, §8.5 плану): блок «Проєкт наступного року» вкладки Lifecycle — попередній і наступний рік
 * посиланнями, позначка «створено автоматично», стан чернетки наступника з переходом до її активації, попередження перед
 * активацією (якщо цей проєкт — чернетка) і дія «Створити проєкт наступного року» з підтвердженням і результатом
 * (лічильники перенесеного й пропущеного — з відповіді сервера).
 *
 * ⛔ `F-19`: стан читає лише `Project.Manage` з грантом Manage (`ProjectRolloverHandlers.GetAsync`) — без них блоку
 * немає зовсім, а не 403 на екрані. Дію показує сервер (`canCreate`: проєкт на один календарний рік і наступника ще
 * немає); право на неї — те саме, що в клону.
 */
export function NextYearPanel({
  projectId,
  projectStatus,
  canManage,
}: {
  readonly projectId: number;
  readonly projectStatus: string;
  readonly canManage: boolean;
}): JSX.Element | null {
  const rollover = useQuery({
    queryKey: projectRolloverKey(projectId),
    queryFn: () => fetchProjectRollover(projectId),
    enabled: canManage,
  });

  if (!canManage) return null;

  return (
    <Stack component="section" gap="xs" mt="lg" aria-labelledby="project-next-year-title" data-project-next-year="" maw={880}>
      <Title order={2} size="h4" fz="md" id="project-next-year-title">
        {t('projects.rollover.title')}
      </Title>
      <Text size="sm" c="dimmed">
        {t('projects.rollover.hint')}
      </Text>
      <AsyncBoundary<ProjectRolloverView>
        isPending={rollover.isPending}
        error={rollover.error}
        data={rollover.data}
        skeleton="form"
        onRetry={() => void rollover.refetch()}
      >
        {(view) => <NextYearBody projectId={projectId} projectStatus={projectStatus} view={view} />}
      </AsyncBoundary>
    </Stack>
  );
}

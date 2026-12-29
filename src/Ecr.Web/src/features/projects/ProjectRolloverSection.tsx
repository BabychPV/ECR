import { Suspense, useState, type JSX } from 'react';
import { Skeleton } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { FormModal } from '@/shared/ui/FormModal';
import type { ProjectSummary } from './projectYear';
import { fetchProjectRollover, projectRolloverKey, type ProjectRolloverView } from './rolloverApi';
import { SettingRow } from './SettingRow';
import { fetchRolloverRecipients, rolloverRecipientsKey } from './rollover/rolloverRecipientsApi';
import { lazyPart } from '@/shared/ui/lazyPart';

/* Dialogs are behind `import()` (route budget `D-132`): needed only after a click. */
const ProjectRolloverDialog = lazyPart(async () => ({
  default: (await import('./ProjectRolloverDialogs')).ProjectRolloverDialog,
}));
const ProjectRolloverDefaultsDialog = lazyPart(async () => ({
  default: (await import('./ProjectRolloverDialogs')).ProjectRolloverDefaultsDialog,
}));
/* ✎ 15.12: the recipients editor is also a separate chunk (table, search), the section stays light without it. */
const RolloverRecipientsEditor = lazyPart(async () => ({
  default: (await import('./rollover/RolloverRecipientsEditor')).RolloverRecipientsEditor,
}));

/** "Enabled/disabled" for a settings row. */
const onOff = (enabled: boolean): string =>
  enabled ? t('projects.rollover.settings.on') : t('projects.rollover.settings.off');

/** "Enabled/disabled" for a status chip. */
const chipOnOff = (enabled: boolean): string => (enabled ? t('projects.general.on') : t('projects.general.off'));

/** Effective year rollover values on a project: "as in the system: …" or "own: …". */
function RolloverRow({
  view,
  archived,
  onChange,
}: {
  readonly view: ProjectRolloverView;
  readonly archived: boolean;
  readonly onChange: () => void;
}): JSX.Element {
  const days =
    view.rolloverLeadDays === null
      ? t('projects.rollover.settings.daysSystem', { days: view.effectiveRolloverLeadDays })
      : t('projects.rollover.settings.daysOwn', { days: view.rolloverLeadDays });

  return (
    <SettingRow
      id="rollover"
      label={t('projects.rollover.title')}
      help={`${t('projects.rollover.settings.hint')} ${t('projects.rollover.settings.changeDesc')}`}
      value={
        view.rolloverEnabled === null
          ? t('projects.rollover.settings.enabledSystem', { state: onOff(view.effectiveRolloverEnabled) })
          : t('projects.rollover.settings.enabledOwn', { state: onOff(view.rolloverEnabled) })
      }
      sub={
        <>
          {days}
          {!view.eligible && (
            <span data-rollover-settings-not-eligible=""> · {t('projects.rollover.notEligible')}</span>
          )}
        </>
      }
      status={chipOnOff(view.effectiveRolloverEnabled)}
      rowAttr={{ 'data-project-rollover': '' }}
      action={archived ? null : { name: t('projects.rollover.settings.change'), onClick: onChange }}
    />
  );
}

/** ✎ project-general-ui: notification recipients — a summary row; the editor opens as a dialog (unchanged). */
function RecipientsRow({ projectId }: { readonly projectId: number }): JSX.Element {
  const [asked, setAsked] = useState(false);
  const [opened, setOpened] = useState(false);
  const [dirty, setDirty] = useState(false);
  const view = useQuery({
    queryKey: rolloverRecipientsKey(projectId),
    queryFn: () => fetchRolloverRecipients(projectId),
  });
  const data = view.data;
  const names = data?.recipients.map((r) => r.name) ?? [];
  const now = data?.effective.map((e) => e.displayName) ?? [];

  return (
    <>
      <SettingRow
        id="rollover-recipients"
        label={t('projects.general.recipients')}
        help={t('projectRollover.recipients.hint')}
        value={data === undefined ? '…' : names.length > 0 ? names.join(', ') : t('projectRollover.recipients.empty')}
        sub={
          data === undefined
            ? null
            : `${t('projectRollover.recipients.effective')}: ${now.length > 0 ? now.join(', ') : t('projectRollover.recipients.effectiveNone')}`
        }
        status={data === undefined ? null : t('projects.general.recipientsCount', { count: names.length })}
        rowAttr={{ 'data-project-rollover-recipients-row': '' }}
        action={{
          label: t('projects.general.edit'),
          name: t('projects.general.recipientsEdit'),
          onClick: () => {
            setAsked(true);
            setOpened(true);
          },
        }}
      />
      {asked && (
        <FormModal
          opened={opened}
          onClose={() => setOpened(false)}
          size="lg"
          title={t('projects.general.recipients')}
          dirty={dirty}
        >
          <Suspense fallback={<Skeleton height={120} radius="sm" />}>
            <div data-project-rollover-recipients="">
              <RolloverRecipientsEditor projectId={projectId} onDirtyChange={setDirty} />
            </div>
          </Suspense>
        </FormModal>
      )}
    </>
  );
}

/**
 * ✎ project-window (stage 5, §8.5 of the plan): the "Next-year project" section of the General tab — whether the system creates the next year
 * draft itself and how many days before the year end (on the project or "as in the system"), the change action; for GLOBAL
 * `Project.Manage` — also the system defaults (main switch, N and K), like the system default project window next to it.
 *
 * ⛔ `F-19`: project settings are read and changed only by `Project.Manage` with the Manage grant (`ProjectRolloverHandlers`);
 * the system ones — global `Project.Manage` (`ProjectRolloverSettingsHandlers`). With neither — there is no section.
 * ✎ stage 6 (15.12): under the project settings — the year rollover notification recipients (`RolloverRecipientsEditor` with
 * `projectId`), with the same right `Project.Manage` + Manage grant; none for an archived project (like the change actions).
 * ✎ stage 7, portion 2 (P1): next to the system defaults — "Archive…" (switches for auto-mark and nightly transfer,
 * `ArchiveSettingsDialog`), also only for global `Project.Manage`.
 */
export function ProjectRolloverSection({
  project,
  canManage,
  canManageDefault = false,
}: {
  readonly project: ProjectSummary;
  /** `Project.Manage` + the Manage grant on the project. */
  readonly canManage: boolean;
  /** Global `Project.Manage`: show the "system defaults" action. */
  readonly canManageDefault?: boolean;
}): JSX.Element | null {
  // The dialog is mounted on first opening and stays (reopening — without the chunk flicker).
  const [projectAsked, setProjectAsked] = useState(false);
  const [projectOpened, setProjectOpened] = useState(false);
  const [defaultsAsked, setDefaultsAsked] = useState(false);
  const [defaultsOpened, setDefaultsOpened] = useState(false);

  const rollover = useQuery({
    queryKey: projectRolloverKey(project.id),
    queryFn: () => fetchProjectRollover(project.id),
    enabled: canManage,
  });

  if (!canManage && !canManageDefault) return null;

  const archived = project.status === 'Archived';

  return (
    <>
      {canManage && (
        <AsyncBoundary<ProjectRolloverView>
          isPending={rollover.isPending}
          error={rollover.error}
          data={rollover.data}
          skeleton="form"
          onRetry={() => void rollover.refetch()}
        >
          {(view) => (
            <>
              <RolloverRow
                view={view}
                archived={archived}
                onChange={() => {
                  setProjectAsked(true);
                  setProjectOpened(true);
                }}
              />
              {projectAsked && (
                <Suspense fallback={null}>
                  <ProjectRolloverDialog
                    opened={projectOpened}
                    onClose={() => setProjectOpened(false)}
                    projectId={project.id}
                    projectCode={project.code}
                    view={view}
                  />
                </Suspense>
              )}
            </>
          )}
        </AsyncBoundary>
      )}

      {canManage && !archived && <RecipientsRow projectId={project.id} />}

      {canManageDefault && (
        <SettingRow
          id="rollover-default"
          label={t('projects.general.rolloverDefault')}
          help={t('projects.rollover.defaults.actionDesc')}
          value={t('projects.general.rolloverDefaultValue')}
          status={t('projects.general.allProjects')}
          action={{
            name: t('projects.rollover.defaults.action'),
            onClick: () => {
              setDefaultsAsked(true);
              setDefaultsOpened(true);
            },
          }}
        />
      )}

      {defaultsAsked && (
        <Suspense fallback={null}>
          <ProjectRolloverDefaultsDialog opened={defaultsOpened} onClose={() => setDefaultsOpened(false)} />
        </Suspense>
      )}
    </>
  );
}

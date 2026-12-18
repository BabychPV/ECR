import { Suspense, lazy, useState, type JSX } from 'react';
import { Skeleton } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { FormModal } from '@/shared/ui/FormModal';
import type { ProjectSummary } from './projectYear';
import { fetchProjectRollover, projectRolloverKey, type ProjectRolloverView } from './rolloverApi';
import { SettingRow } from './SettingRow';
import { fetchRolloverRecipients, rolloverRecipientsKey } from './rollover/rolloverRecipientsApi';

/* Діалоги — за `import()` (бюджет маршруту `D-132`): потрібні лише після кліку. */
const ProjectRolloverDialog = lazy(async () => ({
  default: (await import('./ProjectRolloverDialogs')).ProjectRolloverDialog,
}));
const ProjectRolloverDefaultsDialog = lazy(async () => ({
  default: (await import('./ProjectRolloverDialogs')).ProjectRolloverDefaultsDialog,
}));
/* ✎ 15.12: редактор отримувачів — теж окремим чанком (таблиця, пошук), розділ без нього лишається легким. */
const RolloverRecipientsEditor = lazy(async () => ({
  default: (await import('./rollover/RolloverRecipientsEditor')).RolloverRecipientsEditor,
}));

/** «Увімкнено/вимкнено» для рядка налаштувань. */
const onOff = (enabled: boolean): string =>
  enabled ? t('projects.rollover.settings.on') : t('projects.rollover.settings.off');

/** «Увімкнено/вимкнено» для чипа статусу. */
const chipOnOff = (enabled: boolean): string => (enabled ? t('projects.general.on') : t('projects.general.off'));

/** Чинні значення переходу року на проєкті: «як у системі: …» або «власне: …». */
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

/** ✎ project-general-ui: отримувачі сповіщень — рядок зі зведенням; редактор відкривається діалогом (без змін у ньому). */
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
 * ✎ project-window (етап 5, §8.5 плану): розділ «Next-year project» вкладки General — чи створює система чернетку
 * наступного року сама і за скільки днів до кінця року (на проєкті або «як у системі»), дія зміни; для ГЛОБАЛЬНОГО
 * `Project.Manage` — ще й системні типові (головний перемикач, N і K), як системне типове вікна проєкту поруч.
 *
 * ⛔ `F-19`: налаштування проєкту читає й змінює лише `Project.Manage` з грантом Manage (`ProjectRolloverHandlers`);
 * системні — глобальне `Project.Manage` (`ProjectRolloverSettingsHandlers`). Без жодного — розділу немає.
 * ✎ етап 6 (15.12): під налаштуваннями проєкту — отримувачі сповіщень переходу року (`RolloverRecipientsEditor` з
 * `projectId`), за тим самим правом `Project.Manage` + грант Manage; для архівного проєкту — немає (як і дії зміни).
 * ✎ етап 7, порція 2 (P1): поруч із системними типовими — «Архів…» (перемикачі автопозначки й нічного перенесення,
 * `ArchiveSettingsDialog`), теж лише глобальному `Project.Manage`.
 */
export function ProjectRolloverSection({
  project,
  canManage,
  canManageDefault = false,
}: {
  readonly project: ProjectSummary;
  /** `Project.Manage` + грант Manage на проєкт. */
  readonly canManage: boolean;
  /** Глобальне `Project.Manage`: показати дію «системні типові». */
  readonly canManageDefault?: boolean;
}): JSX.Element | null {
  // Діалог монтується з першим відкриттям і лишається (повторне відкриття — без миготіння чанка).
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

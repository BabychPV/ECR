import { Suspense, lazy, useState, type JSX } from 'react';
import { Button, Skeleton, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { KeyValue } from '@/shared/ui/KeyValue';
import type { ProjectSummary } from './projectYear';
import { fetchProjectRollover, projectRolloverKey, type ProjectRolloverView } from './rolloverApi';
import { SettingsAction } from './SettingsAction';

/* Діалоги — за `import()` (бюджет маршруту `D-132`): потрібні лише після кліку. */
const ProjectRolloverDialog = lazy(async () => ({
  default: (await import('./ProjectRolloverDialogs')).ProjectRolloverDialog,
}));
const ProjectRolloverDefaultsDialog = lazy(async () => ({
  default: (await import('./ProjectRolloverDialogs')).ProjectRolloverDefaultsDialog,
}));
const ArchiveSettingsDialog = lazy(async () => ({
  default: (await import('./archive/ArchiveSettingsDialog')).ArchiveSettingsDialog,
}));
/* ✎ 15.12: редактор отримувачів — теж окремим чанком (таблиця, пошук), розділ без нього лишається легким. */
const RolloverRecipientsEditor = lazy(async () => ({
  default: (await import('./rollover/RolloverRecipientsEditor')).RolloverRecipientsEditor,
}));

/** «Увімкнено/вимкнено» для рядка налаштувань. */
const onOff = (enabled: boolean): string =>
  enabled ? t('projects.rollover.settings.on') : t('projects.rollover.settings.off');

/** Чинні значення переходу року на проєкті: «як у системі: …» або «власне: …». */
function RolloverValues({ view }: { readonly view: ProjectRolloverView }): JSX.Element {
  return (
    <Stack gap="xs">
      <KeyValue
        wide
        items={[
          {
            label: t('projects.rollover.settings.enabled'),
            value:
              view.rolloverEnabled === null
                ? t('projects.rollover.settings.enabledSystem', { state: onOff(view.effectiveRolloverEnabled) })
                : t('projects.rollover.settings.enabledOwn', { state: onOff(view.rolloverEnabled) }),
          },
          {
            label: t('projects.rollover.settings.leadDays'),
            value:
              view.rolloverLeadDays === null
                ? t('projects.rollover.settings.daysSystem', { days: view.effectiveRolloverLeadDays })
                : t('projects.rollover.settings.daysOwn', { days: view.rolloverLeadDays }),
          },
        ]}
      />
      {!view.eligible && (
        <Text size="sm" c="dimmed" data-rollover-settings-not-eligible="">
          {t('projects.rollover.notEligible')}
        </Text>
      )}
    </Stack>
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
  const [archiveAsked, setArchiveAsked] = useState(false);
  const [archiveOpened, setArchiveOpened] = useState(false);

  const rollover = useQuery({
    queryKey: projectRolloverKey(project.id),
    queryFn: () => fetchProjectRollover(project.id),
    enabled: canManage,
  });

  if (!canManage && !canManageDefault) return null;

  const archived = project.status === 'Archived';

  return (
    <Stack gap="xs" data-project-rollover="">
      <Text size="sm" c="dimmed">
        {t('projects.rollover.settings.hint')}
      </Text>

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
              <RolloverValues view={view} />
              {!archived && (
                <SettingsAction id="rollover" description={t('projects.rollover.settings.changeDesc')}>
                  {(describedBy) => (
                    <Button
                      variant="default"
                      aria-describedby={describedBy}
                      onClick={() => {
                        setProjectAsked(true);
                        setProjectOpened(true);
                      }}
                    >
                      {t('projects.rollover.settings.change')}
                    </Button>
                  )}
                </SettingsAction>
              )}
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

      {canManage && !archived && (
        <Suspense fallback={<Skeleton height={120} radius="sm" />}>
          <div data-project-rollover-recipients="">
            <RolloverRecipientsEditor projectId={project.id} />
          </div>
        </Suspense>
      )}

      {canManageDefault && (
        <SettingsAction id="rollover-default" description={t('projects.rollover.defaults.actionDesc')}>
          {(describedBy) => (
            <Button
              variant="default"
              aria-describedby={describedBy}
              onClick={() => {
                setDefaultsAsked(true);
                setDefaultsOpened(true);
              }}
            >
              {t('projects.rollover.defaults.action')}
            </Button>
          )}
        </SettingsAction>
      )}

      {defaultsAsked && (
        <Suspense fallback={null}>
          <ProjectRolloverDefaultsDialog opened={defaultsOpened} onClose={() => setDefaultsOpened(false)} />
        </Suspense>
      )}

      {canManageDefault && (
        <SettingsAction id="archive-settings" description={t('projects.archiveSettings.actionDesc')}>
          {(describedBy) => (
            <Button
              variant="default"
              aria-describedby={describedBy}
              onClick={() => {
                setArchiveAsked(true);
                setArchiveOpened(true);
              }}
            >
              {t('projects.archiveSettings.action')}
            </Button>
          )}
        </SettingsAction>
      )}

      {archiveAsked && (
        <Suspense fallback={null}>
          <ArchiveSettingsDialog opened={archiveOpened} onClose={() => setArchiveOpened(false)} />
        </Suspense>
      )}
    </Stack>
  );
}

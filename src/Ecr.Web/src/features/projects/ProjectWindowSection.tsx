import { Suspense, useState, type JSX } from 'react';
import type { PeriodCalendarDto } from '@/api/types';
import { t } from '@/shared/i18n';
import type { ProjectSummary } from './projectYear';
import { SettingRow } from './SettingRow';
import { dayText, projectYearRange, windowLastDay } from './windowModel';
import { lazyPart } from '@/shared/ui/lazyPart';

/* Dialogs are behind `import()` (route budget `D-132`): needed only after a click. */
const ProjectWindowDialog = lazyPart(async () => ({
  default: (await import('./ProjectWindowDialog')).ProjectWindowDialog,
}));
const ProjectWindowDefaultDialog = lazyPart(async () => ({
  default: (await import('./ProjectWindowDefaultDialog')).ProjectWindowDefaultDialog,
}));
const ProjectOwnerDialog = lazyPart(async () => ({
  default: (await import('./ProjectOwnerDialog')).ProjectOwnerDialog,
}));

/**
 * ✎ project-window (stage 2, §5.3 of the plan): the "Project window" section of the General tab — project year, offset ("as in the system:
 * N" or an own number), the last day of the window, the owner; the "Change…" actions open dialogs (window change — with a reason and
 * a consequence preview).
 *
 * ⚠ Numbers come from the server (`effectiveWindowOffsetDays`, `windowOffsetSource`, `windowEndsAtUtc` of the project list): the client
 * does not compute the window. The project year — from the period calendar. An older server without these fields — rows are simply not drawn.
 *
 * ⛔ An archived project is read-only with an explanation: the server would refuse with `409 projectArchivedWindow`. Actions are seen only by
 * `Project.Manage` with the Manage grant (`F-19`).
 *
 * ✎ Decision 13.12: the system default (the "as in the system" number and auto-return after the year end) — an action of this same section for
 * GLOBAL `Project.Manage` (`canManageDefault`), next to the number it sets; it does not depend on the project grant or on being archived
 * — this is a system setting, not a project one.
 */
export function ProjectWindowSection({
  project,
  calendar,
  canManage,
  canManageDefault = false,
  me,
  canListUsers,
}: {
  readonly project: ProjectSummary;
  readonly calendar: PeriodCalendarDto | undefined;
  readonly canManage: boolean;
  /** Global `Project.Manage`: show the "system default" action. */
  readonly canManageDefault?: boolean;
  readonly me: { readonly userId: number; readonly userName: string | null } | undefined;
  readonly canListUsers: boolean;
}): JSX.Element {
  // The dialog is mounted on first opening and stays (reopening — without the chunk flicker).
  const [windowAsked, setWindowAsked] = useState(false);
  const [windowOpened, setWindowOpened] = useState(false);
  const [ownerAsked, setOwnerAsked] = useState(false);
  const [ownerOpened, setOwnerOpened] = useState(false);
  const [defaultAsked, setDefaultAsked] = useState(false);
  const [defaultOpened, setDefaultOpened] = useState(false);

  const year = projectYearRange(calendar);
  const days = project.effectiveWindowOffsetDays;
  const lastDay = windowLastDay(project.windowEndsAtUtc, project.timeZoneId);
  const archived = project.status === 'Archived';

  // ✎ the status chip is SHORT ("System: 90 days" / "Own: 90 days"): the full "As in the system: …" did not fit and was truncated.
  let offset: string | null = null;
  if (days !== undefined) {
    offset =
      project.windowOffsetSource === 'System'
        ? t('projects.general.windowSystem', { days })
        : t('projects.window.offsetOwn', { days });
  }

  const lastDayText = lastDay === null ? null : `${t('projects.window.end')}: ${dayText(lastDay)}`;
  const canEdit = !archived && canManage;

  return (
    <>
      <SettingRow
        id="window"
        label={t('projects.window.title')}
        help={`${t('projects.window.hint')} ${t('projects.window.endHint')}`}
        value={year === null ? '—' : t('projects.window.yearRange', { from: dayText(year.from), to: dayText(year.to) })}
        sub={
          archived ? (
            <span data-project-window-archived="">{t('projects.window.archivedReadOnly')}</span>
          ) : (
            lastDayText
          )
        }
        status={offset}
        rowAttr={{ 'data-project-window': '' }}
        action={
          canEdit
            ? {
                name: t('projects.window.change'),
                onClick: () => {
                  setWindowAsked(true);
                  setWindowOpened(true);
                },
              }
            : null
        }
      />
      <SettingRow
        id="owner"
        label={t('projects.owner.label')}
        help={t('projects.owner.changeDesc')}
        value={project.ownerDisplayName ?? t('projects.owner.none')}
        action={
          canEdit
            ? {
                name: t('projects.owner.change'),
                onClick: () => {
                  setOwnerAsked(true);
                  setOwnerOpened(true);
                },
              }
            : null
        }
      />
      {canManageDefault && (
        <SettingRow
          id="window-default"
          label={t('projects.general.windowDefault')}
          help={t('projects.windowDefault.actionDesc')}
          value={t('projects.general.windowDefaultValue')}
          status={t('projects.general.allProjects')}
          action={{
            name: t('projects.windowDefault.action'),
            onClick: () => {
              setDefaultAsked(true);
              setDefaultOpened(true);
            },
          }}
        />
      )}

      {defaultAsked && (
        <Suspense fallback={null}>
          <ProjectWindowDefaultDialog opened={defaultOpened} onClose={() => setDefaultOpened(false)} />
        </Suspense>
      )}
      {windowAsked && (
        <Suspense fallback={null}>
          <ProjectWindowDialog opened={windowOpened} onClose={() => setWindowOpened(false)} project={project} />
        </Suspense>
      )}
      {ownerAsked && (
        <Suspense fallback={null}>
          <ProjectOwnerDialog
            opened={ownerOpened}
            onClose={() => setOwnerOpened(false)}
            project={project}
            me={me}
            canListUsers={canListUsers}
          />
        </Suspense>
      )}
    </>
  );
}

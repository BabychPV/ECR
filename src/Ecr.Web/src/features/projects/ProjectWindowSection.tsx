import { Suspense, lazy, useState, type JSX } from 'react';
import type { PeriodCalendarDto } from '@/api/types';
import { t } from '@/shared/i18n';
import type { ProjectSummary } from './projectYear';
import { SettingRow } from './SettingRow';
import { dayText, projectYearRange, windowLastDay } from './windowModel';

/* Діалоги — за `import()` (бюджет маршруту `D-132`): потрібні лише після кліку. */
const ProjectWindowDialog = lazy(async () => ({
  default: (await import('./ProjectWindowDialog')).ProjectWindowDialog,
}));
const ProjectWindowDefaultDialog = lazy(async () => ({
  default: (await import('./ProjectWindowDefaultDialog')).ProjectWindowDefaultDialog,
}));
const ProjectOwnerDialog = lazy(async () => ({
  default: (await import('./ProjectOwnerDialog')).ProjectOwnerDialog,
}));

/**
 * ✎ project-window (етап 2, §5.3 плану): розділ «Вікно проєкту» вкладки General — рік проєкту, зміщення («як у системі:
 * N» або власне число), останній день вікна, власник; дії «Change…» відкривають діалоги (зміна вікна — з причиною і
 * переглядом наслідків).
 *
 * ⚠ Числа — із сервера (`effectiveWindowOffsetDays`, `windowOffsetSource`, `windowEndsAtUtc` переліку проєктів): клієнт
 * вікна не обчислює. Рік проєкту — з календаря періодів. Старіший сервер без цих полів — рядки просто не малюються.
 *
 * ⛔ Архівний проєкт — лише читання з поясненням: сервер відмовив би `409 projectArchivedWindow`. Дії бачить лише
 * `Project.Manage` з грантом Manage (`F-19`).
 *
 * ✎ Рішення 13.12: системне типове (число «як у системі» й автоповернення після кінця року) — дія цього ж розділу для
 * ГЛОБАЛЬНОГО `Project.Manage` (`canManageDefault`), поруч із числом, яке воно задає; від гранта на проєкт і архівності
 * вона не залежить — це налаштування системи, а не проєкту.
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
  /** Глобальне `Project.Manage`: показати дію «системне типове». */
  readonly canManageDefault?: boolean;
  readonly me: { readonly userId: number; readonly userName: string | null } | undefined;
  readonly canListUsers: boolean;
}): JSX.Element {
  // Діалог монтується з першим відкриттям і лишається (повторне відкриття — без миготіння чанка).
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

  // ✎ чип статусу — КОРОТКИЙ («System: 90 days» / «Own: 90 days»): повне «As in the system: …» не вміщалось і обрізалось.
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

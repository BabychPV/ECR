import { Suspense, lazy, useState, type JSX } from 'react';
import { t } from '@/shared/i18n';
import type { ProjectSummary } from './projectYear';
import { SettingRow } from './SettingRow';

/* Діалог — за `import()` (бюджет маршруту `D-132`): потрібен лише після кліку. */
const StreamEnforcementDialog = lazy(async () => ({
  default: (await import('./StreamEnforcementDialog')).StreamEnforcementDialog,
}));

/**
 * ✎ project-window (етап 4, рішення людини 13.12): розділ «PI stream rules» вкладки General — чи ввімкнені на проєкті
 * суворі правила потоків («один потік — один об'єкт») і дія перемикання. Увімкнення спершу показує порушення (сервер
 * відмовить, поки вони є); вимкнення — лише причина.
 *
 * ⚠ Стан — із сервера (`streamEnforcement` переліку проєктів); старіший сервер без поля — розділ нічого не малює.
 * ⛔ Архівний проєкт — лише читання з поясненням. Дію бачить лише `Project.Manage` з грантом Manage (`F-19`).
 */
export function StreamEnforcementSection({
  project,
  canManage,
}: {
  readonly project: ProjectSummary;
  readonly canManage: boolean;
}): JSX.Element | null {
  // Діалог монтується з першим відкриттям і лишається (повторне відкриття — без миготіння чанка).
  const [asked, setAsked] = useState(false);
  const [opened, setOpened] = useState(false);

  const level = project.streamEnforcement;
  if (level === undefined) return null;

  const enforced = level === 'Enforced';
  const archived = project.status === 'Archived';

  const canEdit = !archived && canManage;

  return (
    <>
      <SettingRow
        id="stream-rules"
        label={t('projects.streamRules.title')}
        help={t('projects.streamRules.hint')}
        value={enforced ? t('projects.streamRules.on') : t('projects.streamRules.off')}
        sub={archived ? <span data-stream-rules-archived="">{t('projects.streamRules.archivedReadOnly')}</span> : null}
        status={enforced ? t('projects.streamRules.on') : t('projects.streamRules.off')}
        rowAttr={{ 'data-stream-rules': enforced ? 'on' : 'off' }}
        action={
          canEdit
            ? {
                name: enforced ? t('projects.streamRules.disable') : t('projects.streamRules.enable'),
                onClick: () => {
                  setAsked(true);
                  setOpened(true);
                },
              }
            : null
        }
      />

      {asked && (
        <Suspense fallback={null}>
          <StreamEnforcementDialog opened={opened} onClose={() => setOpened(false)} project={project} />
        </Suspense>
      )}
    </>
  );
}

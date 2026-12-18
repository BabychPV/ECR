import { Suspense, lazy, useState, type JSX } from 'react';
import { t } from '@/shared/i18n';
import { SettingRow } from './SettingRow';

/* Діалог — за `import()` (бюджет маршруту `D-132`): потрібен лише після кліку. */
const ArchiveSettingsDialog = lazy(async () => ({
  default: (await import('./archive/ArchiveSettingsDialog')).ArchiveSettingsDialog,
}));

/**
 * ✎ project-general-ui: «Archive settings…» (системні перемикачі автопозначки й нічного перенесення; етап 7, порція 2)
 * — окремий рядок групи «Time zone and archive»; раніше це була дія розділу «Next-year project». Лише глобальне
 * `Project.Manage` (рішає сторінка).
 */
export function ArchiveSettingsRow(): JSX.Element {
  const [asked, setAsked] = useState(false);
  const [opened, setOpened] = useState(false);

  return (
    <>
      <SettingRow
        id="archive-settings"
        label={t('projects.general.archive')}
        help={t('projects.archiveSettings.actionDesc')}
        value={t('projects.general.archiveValue')}
        status={t('projects.general.allProjects')}
        action={{
          name: t('projects.archiveSettings.action'),
          onClick: () => {
            setAsked(true);
            setOpened(true);
          },
        }}
      />
      {asked && (
        <Suspense fallback={null}>
          <ArchiveSettingsDialog opened={opened} onClose={() => setOpened(false)} />
        </Suspense>
      )}
    </>
  );
}

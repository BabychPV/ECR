import { Suspense, useState, type JSX } from 'react';
import { t } from '@/shared/i18n';
import { SettingRow } from './SettingRow';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/* The dialog is behind `import()` (route budget `D-132`): needed only after a click. */
const ArchiveSettingsDialog = lazyPart(async () => ({
  default: (await import('./archive/ArchiveSettingsDialog')).ArchiveSettingsDialog,
}), DialogNotLoaded);

/**
 * ✎ project-general-ui: "Archive settings…" (system switches for auto-mark and nightly transfer; stage 7, portion 2)
 * — a separate row of the "Time zone and archive" group; previously this was an action of the "Next-year project" section. Global only
 * `Project.Manage` (decided by the page).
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

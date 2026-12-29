import { Suspense, useState, type JSX } from 'react';
import { t } from '@/shared/i18n';
import type { ProjectSummary } from './projectYear';
import { SettingRow } from './SettingRow';
import { lazyPart } from '@/shared/ui/lazyPart';

/* The dialog is behind `import()` (route budget `D-132`): needed only after a click. */
const StreamEnforcementDialog = lazyPart(async () => ({
  default: (await import('./StreamEnforcementDialog')).StreamEnforcementDialog,
}));

/**
 * ✎ project-window (stage 4, human decision 13.12): the "PI stream rules" section of the General tab — whether strict stream rules
 * ("one stream — one object") are enabled on the project, and the switch action. Enabling first shows the violations (the server
 * refuses while they exist); disabling — only a reason.
 *
 * ⚠ The state comes from the server (`streamEnforcement` of the project list); an older server without the field — the section draws nothing.
 * ⛔ An archived project is read-only with an explanation. The action is seen only by `Project.Manage` with the Manage grant (`F-19`).
 */
export function StreamEnforcementSection({
  project,
  canManage,
}: {
  readonly project: ProjectSummary;
  readonly canManage: boolean;
}): JSX.Element | null {
  // The dialog is mounted on first opening and stays (reopening — without the chunk flicker).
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

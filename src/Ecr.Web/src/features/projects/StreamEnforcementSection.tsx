import { Suspense, lazy, useState, type JSX } from 'react';
import { Button, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { KeyValue } from '@/shared/ui/KeyValue';
import type { ProjectSummary } from './projectYear';
import { SettingsAction } from './SettingsAction';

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

  return (
    <Stack gap="xs" data-stream-rules={enforced ? 'on' : 'off'}>
      <Text size="sm" c="dimmed">
        {t('projects.streamRules.hint')}
      </Text>

      <KeyValue
        wide
        items={[
          {
            label: t('projects.streamRules.state'),
            value: enforced ? t('projects.streamRules.on') : t('projects.streamRules.off'),
          },
        ]}
      />

      {archived && (
        <Text size="sm" data-stream-rules-archived="">
          {t('projects.streamRules.archivedReadOnly')}
        </Text>
      )}

      {!archived && canManage && (
        <SettingsAction
          id="stream-rules"
          description={enforced ? t('projects.streamRules.disableDesc') : t('projects.streamRules.enableDesc')}
        >
          {(describedBy) => (
            <Button
              variant="default"
              aria-describedby={describedBy}
              onClick={() => {
                setAsked(true);
                setOpened(true);
              }}
            >
              {enforced ? t('projects.streamRules.disable') : t('projects.streamRules.enable')}
            </Button>
          )}
        </SettingsAction>
      )}

      {asked && (
        <Suspense fallback={null}>
          <StreamEnforcementDialog opened={opened} onClose={() => setOpened(false)} project={project} />
        </Suspense>
      )}
    </Stack>
  );
}

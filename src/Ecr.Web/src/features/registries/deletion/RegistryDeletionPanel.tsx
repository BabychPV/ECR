import { Suspense, useEffect, useState, type JSX } from 'react';
import { Badge, Button, Group, Paper, Text } from '@mantine/core';
import { useNavigate } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import { showDone } from '@/shared/ui/notify';
import { preloadPart } from '@/shared/ui/partFailures';
import { useRegistryDeletionPreview, type RegistryDeletionAction } from './registryDeletion';

// Budget D-132: the dialogs of the constructor are loaded after its first screen.
const loadModal = () => import('./RegistryDeletionModal');
const RegistryDeletionModal = lazyPart(async () => ({ default: (await loadModal()).RegistryDeletionModal }), DialogNotLoaded);

/**
 * The registry list — a literal, like `AdminSourcesPath` in `PurgeProjectModal`: the features layer does not import `app/routes`
 * (ClientLayerRulesTests).
 */
const AdminRegistriesPath = '/admin/registries';

/**
 * ✎ 29.11 (P-1129-REGDEL): "Archive and deletion" on the registry description page (Configure → Registries → a registry).
 *
 * Not archived — "Archive registry…"; archived — "Restore" and "Delete permanently…". The dialog of each step itself
 * shows what interferes. The page renders it only with the `Registry.Delete` right and not under simulation.
 */
export function RegistryDeletionPanel({ code }: { readonly code: string }): JSX.Element {
  const navigate = useNavigate();
  const preview = useRegistryDeletionPreview(code, true);
  useEffect(() => preloadPart(loadModal), []);
  const [action, setAction] = useState<RegistryDeletionAction | null>(null);
  const archived = preview.data?.isArchived === true;

  const done = (finished: RegistryDeletionAction): void => {
    setAction(null);
    if (finished === 'purge') {
      showDone(t('registries.deletion.purged', { code }));
      void navigate(AdminRegistriesPath);
      return;
    }

    showDone(
      finished === 'archive' ? t('registries.deletion.archived', { code }) : t('registries.deletion.restored', { code }),
    );
  };

  return (
    <Paper withBorder p="sm" mt="lg" data-registry-deletion-panel="">
      <Group justify="space-between" align="flex-start" wrap="wrap" gap="sm">
        <div>
          <Group gap="xs">
            <Text fw={600}>{t('registries.deletion.title')}</Text>
            {archived && (
              <Badge color="statusWarning" variant="light" data-registry-archived="">
                {t('registries.deletion.archivedBadge')}
              </Badge>
            )}
          </Group>
          <Text size="sm" c="dimmed" maw={640}>
            {t('registries.deletion.desc')}
          </Text>
        </div>
        <Group gap="xs">
          {preview.data !== undefined && !archived && (
            <Button variant="default" onClick={() => setAction('archive')}>
              {t('registries.deletion.archive')}
            </Button>
          )}
          {archived && (
            <>
              <Button variant="default" onClick={() => setAction('restore')}>
                {t('registries.deletion.restore')}
              </Button>
              <Button color="statusError" variant="light" onClick={() => setAction('purge')}>
                {t('registries.deletion.purge')}
              </Button>
            </>
          )}
        </Group>
      </Group>

      {action !== null && (
        <Suspense fallback={null}>
          <RegistryDeletionModal
            code={code}
            action={action}
            opened
            onClose={() => setAction(null)}
            onDone={() => done(action)}
          />
        </Suspense>
      )}
    </Paper>
  );
}

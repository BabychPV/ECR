import { useState, type JSX } from 'react';
import { Badge, Button, Group, Paper, Text } from '@mantine/core';
import { useNavigate } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { showDone } from '@/shared/ui/notify';
import { RegistryDeletionModal } from './RegistryDeletionModal';
import { useRegistryDeletionPreview, type RegistryDeletionAction } from './registryDeletion';

/**
 * Перелік довідників — літерал, як `AdminSourcesPath` у `PurgeProjectModal`: шар features не імпортує `app/routes`
 * (ClientLayerRulesTests).
 */
const AdminRegistriesPath = '/admin/registries';

/**
 * ✎ 29.11 (P-1129-REGDEL): «Архів і видалення» на сторінці опису довідника (Configure → Registries → довідник).
 *
 * Не архівований — «Archive registry…»; архівований — «Restore» і «Delete permanently…». Діалог кожного кроку сам
 * показує, що заважає. Рендерить сторінка лише з правом `Registry.Delete` і не під симуляцією.
 */
export function RegistryDeletionPanel({ code }: { readonly code: string }): JSX.Element {
  const navigate = useNavigate();
  const preview = useRegistryDeletionPreview(code, true);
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
        <RegistryDeletionModal
          code={code}
          action={action}
          opened
          onClose={() => setAction(null)}
          onDone={() => done(action)}
        />
      )}
    </Paper>
  );
}

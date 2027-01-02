import type { JSX } from 'react';
import { Button, Group, Modal, Stack, Text } from '@mantine/core';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { useEndStandIn, type StandIn } from './api';

/** Asks once before an entry is ended (or cancelled before its first day). */
export function EndStandInDialog({ entry, onClose }: { readonly entry: StandIn; readonly onClose: () => void }): JSX.Element {
  const end = useEndStandIn();
  const loading = usePendingLoading(end.isPending);
  const planned = entry.state === 'Planned';

  return (
    <Modal
      opened
      onClose={onClose}
      title={planned ? t('standIn.end.cancelTitle', { name: entry.standInDisplayName }) : t('standIn.end.title', { name: entry.standInDisplayName })}
    >
      <Stack gap="sm" data-testid="stand-in-end">
        <Text size="sm">
          {planned
            ? t('standIn.end.cancelText', { name: entry.standInDisplayName })
            : t('standIn.end.text', { name: entry.standInDisplayName, owner: entry.ownerDisplayName })}
        </Text>
        {end.error === null ? null : <ErrorAlert error={end.error} />}
        <Group justify="flex-end" gap="sm">
          <Button variant="default" onClick={onClose} data-autofocus>
            {t('standIn.end.keep')}
          </Button>
          <Button
            color="statusError"
            loading={loading}
            onClick={() => {
              if (!end.isPending) end.mutate(entry.id, { onSuccess: onClose });
            }}
            data-testid="stand-in-end-confirm"
          >
            {planned ? t('standIn.action.cancel') : t('standIn.action.endNow')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}

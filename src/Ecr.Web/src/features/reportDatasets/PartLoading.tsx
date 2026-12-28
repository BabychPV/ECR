import type { JSX } from 'react';
import { Group, Loader, Text } from '@mantine/core';
import { t } from '@/shared/i18n';

/** A part of the dataset page that is on its way: without it an empty card reads as "there is nothing". */
export function PartLoading(): JSX.Element {
  return (
    <Group gap="xs" role="status" data-dataset-loading="">
      <Loader size="xs" aria-hidden="true" />
      <Text size="sm" c="dimmed">
        {t('common.loading')}
      </Text>
    </Group>
  );
}

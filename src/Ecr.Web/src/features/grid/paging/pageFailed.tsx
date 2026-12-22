import type { RefObject } from 'react';
import { Button, Group, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { t } from '@/shared/i18n';
import { notificationCloseButtonProps } from '@/shared/ui/notify';
import { problemText } from '@/shared/ui/problemText';

/** One message per table, however many of its pages failed; it stays until the rows come, the retry is pressed or the grid is closed. */
function show(id: string, error: unknown, retry: () => void): void {
  notifications.show({
    id,
    autoClose: false,
    color: 'statusWarning',
    closeButtonProps: notificationCloseButtonProps,
    message: (
      <Group gap="xs" justify="space-between" wrap="nowrap" data-page-failed="">
        <Text size="sm">
          {t('grid.rowsNotLoaded')} {problemText(error).title}
        </Text>
        <Button
          size="compact-sm"
          variant="light"
          onClick={() => {
            notifications.hide(id);
            retry();
          }}
        >
          {t('grid.query.retry')}
        </Button>
      </Group>
    ),
  });
}

/** `error` `null` - nothing on the screen is missing any more. The last word wins: the rows may have come while this module loaded. */
export function tellPageFailed(id: string, error: unknown, shown: RefObject<boolean>, retry: () => void): void {
  if (!shown.current) notifications.hide(id);
  else if (error !== null) {
    show(id, error, () => {
      shown.current = false;
      retry();
    });
  }
}

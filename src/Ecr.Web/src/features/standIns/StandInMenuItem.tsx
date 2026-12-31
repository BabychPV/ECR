import type { JSX } from 'react';
import { Menu, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { useMyStandIns } from './api';

/** The line in the menu under the name. It is there only for a person who owns documents where owners decide, or had somebody in their place. */
export function StandInMenuItem({ onOpen }: { readonly onOpen: () => void }): JSX.Element | null {
  const mine = useMyStandIns();
  if (mine.data === undefined || (mine.data.projects.length === 0 && mine.data.forMe.length === 0)) return null;

  return (
    <Menu.Item onClick={onOpen} data-testid="stand-in-menu">
      {t('standIn.menu')}
      <Text size="xs" c="dimmed">
        {t('standIn.menuHint')}
      </Text>
    </Menu.Item>
  );
}

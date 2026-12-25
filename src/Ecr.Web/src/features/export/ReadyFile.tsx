import type { JSX } from 'react';
import { Anchor, CloseButton, Group } from '@mantine/core';
import { notificationCloseButtonProps } from '@/shared/ui/notify';

interface ReadyFileProps {
  readonly href: string;
  readonly label: string;
  readonly onClose: () => void;
  readonly testId?: string;
}

/**
 * The finished file, in the flow of the page. As a notice it lay over the title and the buttons and took their clicks until it was closed;
 * here it has its own place, waits for the person as before, and covers nothing.
 */
export function ReadyFile({ href, label, onClose, testId = 'ready-file' }: ReadyFileProps): JSX.Element {
  return (
    <Group gap="xs" wrap="nowrap" role="status" w="fit-content" data-testid={testId}>
      <Anchor size="sm" href={href} download>
        {label}
      </Anchor>
      <CloseButton size="sm" onClick={onClose} {...notificationCloseButtonProps} />
    </Group>
  );
}

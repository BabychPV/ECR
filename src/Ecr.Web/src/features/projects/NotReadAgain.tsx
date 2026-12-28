import type { JSX } from 'react';
import { Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';

/**
 * F318: a new reading of a project failed and the page still shows the former answer. It says so and lets the reading be repeated; what is already
 * read stays, because a page replaced by an error would hide what the person has just done.
 */
export function NotReadAgain({ error, onRetry }: { readonly error: unknown; readonly onRetry: () => void }): JSX.Element {
  return (
    <Stack gap="xs" mb="sm" data-not-read-again="">
      <Text size="sm">{t('projects.notReadAgain')}</Text>
      <ErrorAlert error={error} onRetry={onRetry} />
    </Stack>
  );
}

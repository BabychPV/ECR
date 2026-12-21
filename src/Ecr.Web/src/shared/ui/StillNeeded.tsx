import type { JSX } from 'react';
import { Text } from '@mantine/core';
import { t } from '@/shared/i18n';

/**
 * The «Still needed: …» line under a create form — what is missing to submit it.
 *
 * ⛔ Shared, not copied into each dialog (`U-18`). While it lived only in
 * `CreateProjectModal`, the neighboring «New registry» had a disabled button with
 * no explanation: two create dialogs in one product — two different
 * contracts. One component — one contract: a disabled confirm button
 * always comes with a list of what is missing.
 *
 * ⚠ Accepts already translated field labels, not keys: the field label in the list
 * must be THE SAME as above the field, and only the form knows it.
 *
 * ⚠ An empty list — nothing is drawn: the form is ready, and a «still
 * needed:» line with no items would read as a failure.
 */
export function StillNeeded({ fields }: { fields: readonly string[] }): JSX.Element | null {
  if (fields.length === 0) return null;

  return (
    <Text size="xs" c="dimmed" mt="sm" data-still-needed>
      {t('common.stillNeeded', { fields: fields.join(', ') })}
    </Text>
  );
}

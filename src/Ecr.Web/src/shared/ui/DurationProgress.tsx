import type { JSX } from 'react';
import { Group, Loader, Text } from '@mantine/core';
import type { DurationPhase } from './useDurationIndicator';

/** Properties of the progress display. */
interface DurationProgressProps {
  /** Phase from `useDurationIndicator`. */
  phase: DurationPhase;
  /** What exactly is in progress - an already translated text (`t('…')`). */
  label: string;
}

/**
 * Progress with text for `1–10 s` actions (`FR-14.26`).
 *
 * Shown only in the `progress` phase; in `none` and `inline` it takes no space -
 * the state of the control itself is enough there.
 *
 * ⚠ There is deliberately no percentage here: a synchronous request does not report how much
 * is left, and an invented percentage lies. Real progress (`FR-14.8`) is in
 * background tasks («My tasks»).
 *
 * ⚠ `role="status"`: the text is announced by the screen reader without stealing focus.
 */
export function DurationProgress({ phase, label }: DurationProgressProps): JSX.Element | null {
  if (phase !== 'progress') return null;

  return (
    <Group gap="xs" wrap="nowrap" role="status" aria-live="polite" data-testid="duration-progress">
      <Loader size="xs" aria-hidden="true" />
      <Text size="sm">{label}</Text>
    </Group>
  );
}

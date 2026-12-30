import type { JSX } from 'react';
import { Box, Button, Code, Group, Paper, Text } from '@mantine/core';
import { formatDateTime, formatTime } from '@/shared/format';
import { t } from '@/shared/i18n';
import { logSuppressedDetail, problemText } from './problemText';
import { EcrApiError } from '@/api/client';
import { isAwaitedMove } from '@/shared/polling/movingReads';
import { MovingText } from './MovingText';

/** The time of a reading; with the date when it was not today. */
export function readTime(since: number): string {
  const at = new Date(since);

  return at.toDateString() === new Date().toDateString() ? formatTime(at) : formatDateTime(at);
}

/**
 * F318, F322: a new reading failed and the page still shows the former answer. It says since when that answer is, and what has been typed
 * stays.
 *
 * ⛔ Only the sentence is an alert: it stays word for word while the readings go on failing, so it is spoken once. The code and the
 * correlation are new at each poll and would be spoken again and again.
 * ⛔ Not behind `import()`: without a connection the part would not come either.
 */
export function NotReadAgain({ error, since, onRetry }: {
  readonly error: unknown;
  /** When what is shown was read (ms). */
  readonly since: number;
  readonly onRetry?: (() => void) | undefined;
}): JSX.Element {
  const shown = problemText(error);
  logSuppressedDetail(shown);

  return (
    <Paper withBorder p="xs" mb="sm" bg="var(--mantine-color-statusWarning-light)" data-not-read-again="">
      <Group justify="space-between" gap="sm">
        <Box flex="1 1 20rem">
          <Text size="sm" role="alert">{t('common.notReadAgain', { time: readTime(since) })}</Text>
          <Text size="xs">
            {isAwaitedMove(error) ? <MovingText error={error} /> : shown.title}
            {error instanceof EcrApiError && <> <Code>{error.problem.errorCode}</Code> <Code>{error.problem.correlationId}</Code></>}
          </Text>
        </Box>
        {onRetry !== undefined && <Button variant="default" onClick={onRetry}>{t('common.retry')}</Button>}
      </Group>
    </Paper>
  );
}

import type { JSX } from 'react';
import { Alert, Button, Group, Stack, Text } from '@mantine/core';
import { EcrApiError } from '@/api/client';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { problemText } from '@/shared/ui/problemText';

/** The server refused to read the source because it is busy with other reads (`SourceReadGate`, 503). */
export function isSourceBusy(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.status === 503;
}

/**
 * PI read error in the wizard (catalog, columns, preview, probe read). 503 is not a breakage: the source is busy
 * with other reads (per process and per user — a ceiling), so the person sees "busy, try in a moment" and a button
 * "Retry". ⛔ No self-retry: requests are `retry: false`, retry only by the button (otherwise the queue only grows).
 * The other errors — an ordinary `ErrorAlert`.
 */
export function SourceReadError({ error, onRetry }: { readonly error: unknown; readonly onRetry: () => void }): JSX.Element | null {
  if (!isSourceBusy(error)) return <ErrorAlert error={error} onRetry={onRetry} />;
  const detail = problemText(error).detail;

  return (
    <Alert color="statusWarning" title={t('piWizard.sourceBusy')} role="alert" data-wizard-source-busy="">
      <Stack gap="xs">
        {detail !== null && <Text size="sm">{detail}</Text>}
        <Group gap="xs">
          <Button variant="default" size="xs" onClick={onRetry}>
            {t('common.retry')}
          </Button>
        </Group>
      </Stack>
    </Alert>
  );
}

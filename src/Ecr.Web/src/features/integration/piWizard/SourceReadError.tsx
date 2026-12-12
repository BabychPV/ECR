import type { JSX } from 'react';
import { Alert, Button, Group, Stack, Text } from '@mantine/core';
import { EcrApiError } from '@/api/client';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { problemText } from '@/shared/ui/problemText';

/** Сервер відмовив у читанні джерела, бо воно зайняте іншими читаннями (`SourceReadGate`, 503). */
export function isSourceBusy(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.status === 503;
}

/**
 * Помилка читання PI в майстрі (каталог, колонки, перегляд, пробне читання). 503 — це не поломка: джерело зайняте
 * іншими читаннями (на процес і на користувача — стеля), тож людина бачить «зайнято, спробуйте за мить» і кнопку
 * «Повторити». ⛔ Самоповтору немає: запити з `retry: false`, повтор — лише кнопкою (інакше черга лише росте).
 * Решта помилок — звичайний `ErrorAlert`.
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

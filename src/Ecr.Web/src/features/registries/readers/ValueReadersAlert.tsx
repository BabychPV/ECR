import { useLayoutEffect, useRef, type JSX } from 'react';
import { Alert, Button, Group, Stack, Text } from '@mantine/core';
import { RegistryUsageList } from '@/features/registries/RegistryUsage';
import { t } from '@/shared/i18n';
import type { ReadersQuestion } from './useSaveWithReaders';

/** The question before a save that changes what formulas and scripts read. */
export function ValueReadersAlert({ question }: { readonly question: ReadersQuestion }): JSX.Element {
  const { readers } = question;
  const alert = useRef<HTMLDivElement>(null);
  const keepEditing = useRef<HTMLButtonElement>(null);
  const focusFrom = useRef(question.focusFrom);

  // A save can be asked for far down in a table: the question comes to the person and gives the focus back when it closes.
  useLayoutEffect(() => {
    const box = alert.current;
    const from = focusFrom.current;
    box?.scrollIntoView({ block: 'nearest' });
    keepEditing.current?.focus({ preventScroll: true });

    return () => {
      if (box?.contains(document.activeElement) === true && from instanceof HTMLElement && from.isConnected) from.focus();
    };
  }, []);

  return (
    <Alert
      ref={alert}
      color="statusWarning"
      mt="sm"
      title={readers === null ? t('registries.readers.failedTitle') : t('registries.readers.title', { count: readers.total })}
      data-value-readers={readers === null ? 'failed' : 'found'}
    >
      <Stack gap="xs">
        <Text size="sm">{t(readers === null ? 'registries.readers.failed' : 'registries.readers.effect')}</Text>
        {readers !== null && readers.mayRead > 0 && (
          <Text size="sm">{t('registries.readers.mayRead', { count: readers.mayRead })}</Text>
        )}
        {readers !== null &&
          (readers.namesShown ? (
            <RegistryUsageList usage={readers} />
          ) : (
            <Text size="sm">{t('registries.readers.namesHidden')}</Text>
          ))}
        <Group gap="sm">
          <Button ref={keepEditing} variant="default" onClick={question.onKeepEditing}>
            {t('registries.readers.keepEditing')}
          </Button>
          <Button variant="default" onClick={question.onSave}>
            {t('registries.readers.saveAnyway')}
          </Button>
        </Group>
      </Stack>
    </Alert>
  );
}

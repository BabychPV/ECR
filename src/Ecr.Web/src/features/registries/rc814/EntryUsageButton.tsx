import { Suspense, useState, type JSX } from 'react';
import { Button } from '@mantine/core';
import type { RegistryEntryDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { lazyPart } from '@/shared/ui/lazyPart';

/**
 * ⚠ The dialog is a separate chunk (`import()`): the registries page does not need it until someone
 * presses the button, and it must not weigh on any initial bundle.
 */
const EntryUsageModal = lazyPart(() => import('./EntryUsageModal'));

/**
 * The "Where used" button in an entry row (FR-8.14) together with its own dialog.
 *
 * ⚠ The open state lives here, not on the page: the page only needs to add a column with this button.
 */
export function EntryUsageButton({
  registryCode,
  entry,
  siblings,
}: {
  registryCode: string;
  entry: RegistryEntryDto;
  siblings: readonly RegistryEntryDto[];
}): JSX.Element {
  const [opened, setOpened] = useState(false);

  return (
    <>
      <Button
        size="xs"
        variant="subtle"
        aria-label={t('registries.entryUsage.actionFor', { code: entry.code })}
        onClick={() => setOpened(true)}
      >
        {t('registries.entryUsage.action')}
      </Button>

      {opened && (
        <Suspense fallback={null}>
          <EntryUsageModal
            registryCode={registryCode}
            entry={entry}
            siblings={siblings}
            onClose={() => setOpened(false)}
          />
        </Suspense>
      )}
    </>
  );
}

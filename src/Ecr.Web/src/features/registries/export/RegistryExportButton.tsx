import { Suspense, type JSX } from 'react';
import { Button } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { RegistryExportMenuProps } from './RegistryExportMenu';
import { InlineNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/** The export menu — as a separate chunk: only this wrapper gets into the page. */
const RegistryExportMenu = lazyPart(() => import('./RegistryExportMenu'), InlineNotLoaded);

/**
 * The registry "Export" button (RT-16) for the registry list and the entry editor.
 *
 * ⚠ While the chunk loads — the same button, disabled: the place in the action row does not jump.
 */
export function RegistryExportButton(props: RegistryExportMenuProps): JSX.Element | null {
  // Managed mode (REG-UI 3/3): the "More" menu item opens the dialog; the chunk loads only then.
  if (props.opened !== undefined) {
    return props.opened ? (
      <Suspense fallback={null}>
        <RegistryExportMenu {...props} />
      </Suspense>
    ) : null;
  }

  return (
    <Suspense
      fallback={
        <Button variant="default" disabled>
          {t('registries.export.button')}
        </Button>
      }
    >
      <RegistryExportMenu {...props} />
    </Suspense>
  );
}

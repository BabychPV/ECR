import { Suspense, useState, type JSX } from 'react';
import { Button } from '@mantine/core';
import type { RegistryDefDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import { lazyPart } from '@/shared/ui/lazyPart';

/*
 * ⚠ The dialog is a lazy chunk (D-132): Mantine `Checkbox`/`Select`/`Textarea` are needed only after
 * a click. The button stays static — the header action row does not shift while the chunk travels. The dialog is
 * always mounted (in the closed state it draws nothing), so the chunk loads together with the
 * page.
 *
 * ⛔ WCAG 2.4.3: the opener (a button or the "More" item) is remembered by `useRestoreFocus` here, not only by
 * Mantine's `returnFocus`: a click before the chunk arrives mounts the dialog already open, Mantine
 * does not see the `opened` false → true transition, and after closing the focus fell to `BODY`.
 */
const SourceKindSwitchDialog = lazyPart(async () => ({
  default: (await import('./SourceKindSwitchDialog')).SourceKindSwitchDialog,
}));

/**
 * Switching the master source by a **set** of registries (`FR-13.10`, `FR-11.4`) — the button and the dialog
 * (`SourceKindSwitchDialog`).
 */
export function SourceKindSwitch({
  registries,
  opened: controlledOpened,
  onClose,
}: {
  registries: RegistryDefDto[];

  /**
   * Managed mode (REG-UI 3/3): `opened` is set — there is no own button, the dialog is opened and
   * closes (the "More" menu item). Without it — the button and the dialog together, as it was.
   */
  opened?: boolean;
  onClose?: () => void;
}): JSX.Element {
  const controlled = controlledOpened !== undefined;
  const [ownOpened, setOwnOpened] = useState(false);
  const opened = controlled ? controlledOpened : ownOpened;
  useRestoreFocus(opened);

  return (
    <>
      {!controlled && (
        <Button variant="default" onClick={() => setOwnOpened(true)}>
          {t('registries.sourceSwitch')}
        </Button>
      )}

      <Suspense fallback={null}>
        <SourceKindSwitchDialog
          registries={registries}
          opened={opened}
          onClose={() => {
            setOwnOpened(false);
            onClose?.();
          }}
        />
      </Suspense>
    </>
  );
}

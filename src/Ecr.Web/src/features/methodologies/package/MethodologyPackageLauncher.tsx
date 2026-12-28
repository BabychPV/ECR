import { Suspense, useState, type JSX } from 'react';
import type { MethodologyDto } from '@/api/types';
import { can, useSession } from '@/shared/session/useSession';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

// ⚠ Dialogs via a lazy `import()`: they are needed only after a click and carry no weight in the page chunk (D-132).
const MethodologyExportDialog = lazyPart(async () => ({
  default: (await import('./MethodologyExportDialog')).MethodologyExportDialog,
}), DialogNotLoaded);

const MethodologyImportDialog = lazyPart(async () => ({
  default: (await import('./MethodologyImportDialog')).MethodologyImportDialog,
}), DialogNotLoaded);

/**
 * Control of the methodology package dialogs: `openExport()` / `openImport()` open them, `dialog` — the node for the page.
 *
 * ⛔ Export is visible with `Calculation.View`, import — with `Calculation.EditFormula`; the server checks the right itself (import — also
 * BEFORE reading the body).
 *
 * ⚠ The dialog is mounted anew on every opening: the selection, file and report start from scratch each time.
 */
export function useMethodologyPackage(methodologies: readonly MethodologyDto[] | undefined): {
  readonly canExport: boolean;
  readonly canImport: boolean;
  readonly openExport: () => void;
  readonly openImport: () => void;
  readonly dialog: JSX.Element | null;
} {
  const session = useSession();
  const [opened, setOpened] = useState<'export' | 'import' | null>(null);
  const canExport = can(session.data, 'Calculation.View');
  const canImport = can(session.data, 'Calculation.EditFormula');
  const close = (): void => setOpened(null);

  return {
    canExport,
    canImport,
    openExport: () => setOpened('export'),
    openImport: () => setOpened('import'),
    dialog:
      opened === 'export' && canExport ? (
        <Suspense fallback={null}>
          <MethodologyExportDialog methodologies={methodologies ?? []} onClose={close} />
        </Suspense>
      ) : opened === 'import' && canImport ? (
        <Suspense fallback={null}>
          <MethodologyImportDialog onClose={close} />
        </Suspense>
      ) : null,
  };
}

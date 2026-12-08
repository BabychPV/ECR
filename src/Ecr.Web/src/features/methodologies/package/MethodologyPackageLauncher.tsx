import { lazy, Suspense, useState, type JSX } from 'react';
import type { MethodologyDto } from '@/api/types';
import { can, useSession } from '@/shared/session/useSession';

// ⚠ Діалоги — ледачим `import()`: вони потрібні лише після кліку й не мають ваги в чанку сторінки (D-132).
const MethodologyExportDialog = lazy(async () => ({
  default: (await import('./MethodologyExportDialog')).MethodologyExportDialog,
}));

const MethodologyImportDialog = lazy(async () => ({
  default: (await import('./MethodologyImportDialog')).MethodologyImportDialog,
}));

/**
 * Керування діалогами пакета методологій: `openExport()` / `openImport()` відкривають, `dialog` — вузол для сторінки.
 *
 * ⛔ Експорт видимий з `Calculation.View`, імпорт — з `Calculation.EditFormula`; сервер перевіряє право сам (імпорт — ще
 * й ДО читання тіла).
 *
 * ⚠ Діалог монтується заново на кожне відкриття: вибір, файл і звіт щоразу з нуля.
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

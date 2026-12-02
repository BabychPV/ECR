import { lazy, Suspense, useState, type JSX } from 'react';
import { can, useSession } from '@/shared/session/useSession';

// ⚠ Діалог — ледачим `import()`: він потрібен лише після кліку «Імпортувати шаблон» і не має ваги в чанку сторінки (D-132).
const TemplateImportDialog = lazy(async () => ({
  default: (await import('./TemplateImportDialog')).TemplateImportDialog,
}));

/**
 * Керування діалогом імпорту пакета шаблону: `open()` відкриває, `dialog` — вузол для сторінки.
 *
 * ⛔ Дія видима лише з `Template.Import` (`allowed`); сервер перевіряє право сам і ДО читання тіла.
 *
 * ⚠ Діалог монтується заново на кожне відкриття: файл, вибір згод і звіт щоразу з нуля.
 */
export function useTemplateImport(): {
  readonly allowed: boolean;
  readonly open: () => void;
  readonly dialog: JSX.Element | null;
} {
  const session = useSession();
  const [opened, setOpened] = useState(false);
  const allowed = can(session.data, 'Template.Import');

  return {
    allowed,
    open: () => setOpened(true),
    dialog:
      allowed && opened ? (
        <Suspense fallback={null}>
          <TemplateImportDialog onClose={() => setOpened(false)} />
        </Suspense>
      ) : null,
  };
}

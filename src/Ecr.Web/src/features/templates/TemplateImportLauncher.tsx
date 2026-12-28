import { Suspense, useState, type JSX } from 'react';
import { can, useSession } from '@/shared/session/useSession';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

// ⚠ The dialog is a lazy `import()`: it is needed only after the click "Import template" and has no weight in the page chunk (D-132).
const TemplateImportDialog = lazyPart(async () => ({
  default: (await import('./TemplateImportDialog')).TemplateImportDialog,
}), DialogNotLoaded);

/**
 * The template package import dialog control: `open()` opens, `dialog` — the node for the page.
 *
 * ⛔ The action is visible only with `Template.Import` (`allowed`); the server checks the right itself and BEFORE reading the body.
 *
 * ⚠ The dialog is mounted anew on every opening: the file, consent choice and report start from scratch each time.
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

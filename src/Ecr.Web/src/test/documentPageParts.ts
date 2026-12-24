import { beforeAll } from 'vitest';

/**
 * Reads the lazy parts of `DocumentPage` before the first test of a file.
 *
 * The page asks for them by itself, and a test that looks at something else ends without them. On a busy machine reading them for the first time
 * then went on after the last test, past the 10 s `settleDynamicImports` gives to what is under way: every test green, the file red.
 */
export function readDocumentPagePartsFirst(): void {
  beforeAll(
    () =>
      Promise.all([
        import('@/features/grid/SheetWorkspace'),
        import('@/features/grid/DocumentPendingHost'),
        import('@/features/grid/RestoreEditsBanner'),
        import('@/features/documents/DocumentHeaderPanel'),
        import('@/features/documents/DocumentActionBar'),
        import('@/features/documents/inspector/DocumentInspector'),
        import('@/features/tableChat/TableChatEntry'),
        import('@/shared/ui/PeriodPicker'),
      ]),
    400_000,
  );
}

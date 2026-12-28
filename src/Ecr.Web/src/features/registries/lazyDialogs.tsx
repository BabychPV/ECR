import { Suspense, type ComponentProps, type JSX } from 'react';
import type { CreateRegistryModal } from './CreateRegistryModal';
import type { DeleteEntryDialog } from './DeleteEntryDialog';
import type { RegistryEntryEditor, ValidityEditor } from './RegistryEntryEditor';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import { dialogNotLoaded, DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/*
 * The registry page dialogs — as lazy chunks (D-132, the `RegistriesPage` route budget).
 *
 * ⚠ Every wrapper is ALWAYS mounted, like the static dialog before it: in the closed state Mantine
 * `Modal` draws nothing, so the page markup is the same, and the chunk loads together with the page.
 *
 * ⛔ WCAG 2.4.3: the opener is remembered by the WRAPPER's `useRestoreFocus`, not only by Mantine's `returnFocus`.
 * That one catches the button on the `opened` false → true transition inside an already mounted `Modal`; if it was pressed
 * before the chunk arrived (milliseconds after the page is shown), the dialog mounts ALREADY open,
 * there was no transition, and after closing the focus fell to `BODY`. The wrapper is always mounted and sees
 * the transition at the click commit, when the focus is still on the button. When the chunk is already there, both return to the same
 * element — the behaviour does not change. The exception is `DeleteEntryDialog` (see its wrapper).
 */
const CreateRegistryModalChunk = lazyPart(async () => ({
  default: (await import('./CreateRegistryModal')).CreateRegistryModal,
}), DialogNotLoaded);

const RegistryEntryEditorChunk = lazyPart(async () => ({
  default: (await import('./RegistryEntryEditor')).RegistryEntryEditor,
}), DialogNotLoaded);

const ValidityEditorChunk = lazyPart(async () => ({
  default: (await import('./RegistryEntryEditor')).ValidityEditor,
}), dialogNotLoaded((part: { readonly entry: unknown }) => part.entry !== null));

/** `CreateRegistryModal` as a lazy chunk. */
export function LazyCreateRegistryModal(props: ComponentProps<typeof CreateRegistryModal>): JSX.Element {
  useRestoreFocus(props.opened);

  return (
    <Suspense fallback={null}>
      <CreateRegistryModalChunk {...props} />
    </Suspense>
  );
}

/** `RegistryEntryEditor` as a lazy chunk. */
export function LazyRegistryEntryEditor(props: ComponentProps<typeof RegistryEntryEditor>): JSX.Element {
  useRestoreFocus(props.opened);

  return (
    <Suspense fallback={null}>
      <RegistryEntryEditorChunk {...props} />
    </Suspense>
  );
}

/** `ValidityEditor` as a lazy chunk. */
export function LazyValidityEditor(props: ComponentProps<typeof ValidityEditor>): JSX.Element {
  useRestoreFocus(props.entry !== null);

  return (
    <Suspense fallback={null}>
      <ValidityEditorChunk {...props} />
    </Suspense>
  );
}

const DeleteEntryDialogChunk = lazyPart(async () => ({
  default: (await import('./DeleteEntryDialog')).DeleteEntryDialog,
}), dialogNotLoaded((part: { readonly entry: unknown }) => part.entry !== null));

/** `DeleteEntryDialog` as a lazy chunk. */
export function LazyDeleteEntryDialog(props: ComponentProps<typeof DeleteEntryDialog>): JSX.Element {
  // ⚠ No `useRestoreFocus` here: `ConfirmModal` has its own and remembers the opener on the first open commit, i.e.
  // when the chunk arrived — the row's "Delete" button is still in focus by then (`lazyDialogs.focus.test.tsx`).
  return (
    <Suspense fallback={null}>
      <DeleteEntryDialogChunk {...props} />
    </Suspense>
  );
}

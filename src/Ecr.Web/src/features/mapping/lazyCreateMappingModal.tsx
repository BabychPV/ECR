import { Suspense, type ComponentProps, type JSX } from 'react';
import type { CreateMappingModal } from './CreateMappingModal';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/*
 * "Add mapping" on the mapping preview page as a lazy chunk (D-132, route budget `MappingPreviewPage`): the form
 * pulls in `NumberInput` (`react-number-format`), the PI AF catalogue and the source probe, but is needed only after a click.
 *
 * ⚠ The wrapper is mounted ALWAYS (the same place where the static dialog was): a closed Mantine `Modal` renders nothing, so
 * the page markup is the same, and the chunk loads together with the page.
 *
 * ⛔ WCAG 2.4.3: the "Add mapping" button is remembered by the WRAPPER's `useRestoreFocus`. Mantine's `returnFocus` catches the opener
 * only on the `opened` false → true transition inside a mounted `Modal`; a click before the chunk arrived mounts the dialog
 * already open, and after closing focus fell on `BODY`. When the chunk is already there, both return to the same button.
 *
 * ⚠ `EntityPipeline` imports `CreateMappingModal` statically: it is itself a lazy chunk, so nothing changes here.
 */
const CreateMappingModalChunk = lazyPart(async () => ({
  default: (await import('./CreateMappingModal')).CreateMappingModal,
}), DialogNotLoaded);

/** `CreateMappingModal` as a lazy chunk. */
export function LazyCreateMappingModal(props: ComponentProps<typeof CreateMappingModal>): JSX.Element {
  useRestoreFocus(props.opened);

  return (
    <Suspense fallback={null}>
      <CreateMappingModalChunk {...props} />
    </Suspense>
  );
}

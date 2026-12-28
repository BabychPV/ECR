import { Suspense, type ComponentProps, type JSX } from 'react';
import type { ConfirmModal } from '@/shared/ui/ConfirmModal';
import type { ReasonModal } from '@/shared/ui/ReasonModal';
import { lazyPart } from '@/shared/ui/lazyPart';

/*
 * The "Activate"/"Recalculate" confirmation and the "Make current" reason on the periods page — as lazy chunks
 * (D-132, `PeriodsPage` route budget): `ConfirmModal` pulls in `List`, and both dialogs are needed only after a click.
 *
 * ⚠ The wrappers are ALWAYS mounted, like the static dialogs before them — NOT `features/workflow/lazyDialogs.tsx`, which mounts
 * the dialog from the first opening: a closed Mantine `Modal` draws nothing, so the page markup is the same, the chunk
 * loads together with the page, and returning focus to the button after closing works as before (Mantine
 * remembers the opener on the `opened` false → true transition).
 */
const ConfirmModalChunk = lazyPart(async () => ({
  default: (await import('@/shared/ui/ConfirmModal')).ConfirmModal,
}));

const ReasonModalChunk = lazyPart(async () => ({
  default: (await import('@/shared/ui/ReasonModal')).ReasonModal,
}));

/** `ConfirmModal` as a lazy chunk, always mounted. */
export function MountedLazyConfirmModal(props: ComponentProps<typeof ConfirmModal>): JSX.Element {
  return (
    <Suspense fallback={null}>
      <ConfirmModalChunk {...props} />
    </Suspense>
  );
}

/** `ReasonModal` as a lazy chunk, always mounted. */
export function MountedLazyReasonModal(props: ComponentProps<typeof ReasonModal>): JSX.Element {
  return (
    <Suspense fallback={null}>
      <ReasonModalChunk {...props} />
    </Suspense>
  );
}

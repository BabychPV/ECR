import type { JSX } from 'react';
import { FloatingNotLoaded, type NotLoadedProps } from '@/shared/ui/lazyPart';
import type { GridDialogsProps } from './GridDialogs';

/** In place of the rare dialogs of the grid: nothing while none of them is open; closing answers «no» to whichever is. */
export function GridDialogsNotLoaded({ onRetry, again = false, part }: NotLoadedProps<GridDialogsProps>): JSX.Element | null {
  const close = part.confirmHint !== null ? part.onCancelConfirm
    : part.batchCount !== null ? part.onCancelBatch
      : part.rejected.length > 0 ? part.onCloseRejected
        : part.showRounded ? part.onCloseRounded : null;

  return close === null ? null : <FloatingNotLoaded onRetry={onRetry} reload={again} onClose={close} />;
}

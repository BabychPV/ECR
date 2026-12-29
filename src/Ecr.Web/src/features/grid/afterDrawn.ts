import { installKeptFrame } from './keptFrame';
import { installTruncationTooltip } from './truncationTooltip';

/** What the grid gets after it is on the screen, in one chunk. */
export function installAfterDrawn(node: HTMLElement): () => void {
  const cleanups = [installTruncationTooltip(node), installKeptFrame(node)];

  return () => { for (const cleanup of cleanups) cleanup(); };
}

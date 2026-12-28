import { showWarning } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';
import { claimPartFailure } from '@/shared/ui/partFailures';

/** A part of the grid that is loaded apart from it and is needed only for an action of the person. */
export interface LazyPiece<T> {
  /** Loads the part in advance (the grid is already on the screen); a failure is said only when the person needs the part. */
  readonly preload: () => void;
  /** The part, if it is already loaded: the action runs at once, in the same event. */
  readonly now: () => T | null;
  /** Loads the part; on a failure says what was not done and how to try again, and gives `null`. The next call loads anew. */
  readonly get: () => Promise<T | null>;
}

/**
 * @param failedKey what was not done, why and what to do (UiString).
 * @param stays the message stays until it is closed, one of this name (`showWarning`).
 */
export function lazyPiece<T>(load: () => Promise<T>, failedKey: string, stays?: string): LazyPiece<T> {
  let loaded: T | null = null;
  const read = async (): Promise<T> => (loaded ??= await load());

  return {
    preload: () => void read().catch(claimPartFailure),
    now: () => loaded,
    get: () =>
      read().catch((error: unknown) => {
        claimPartFailure(error);
        showWarning(t(failedKey), ...(stays === undefined ? [] : [stays]));
        return null;
      }),
  };
}

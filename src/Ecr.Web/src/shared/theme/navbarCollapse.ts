import { useSyncExternalStore } from 'react';

/**
 * Collapsed side menu ("icons only") - a user appearance setting.
 *
 * ⚠ The same model as density (`preferences.ts`): `localStorage` is the cache of the
 * first render (no width jump after F5), the server (`BE-20`, key
 * `navbarCollapsed`) is the source of truth between devices; it synchronizes
 * `usePreferenceSync`.
 */
const StorageKey = 'ecr.navbarCollapsed';

/** Setting key on the server (`PUT /api/v1/me/preferences/navbarCollapsed`). */
export const NavbarCollapsedPreferenceKey = 'navbarCollapsed';

/**
 * User choice; `undefined` - they never chose.
 *
 * ⚠ Reading never fails: in a private window access to `localStorage`
 * throws an exception, and an appearance setting is no reason not to bring the app up.
 */
export function storedNavbarCollapsed(): boolean | undefined {
  try {
    const raw = globalThis.localStorage?.getItem(StorageKey);
    if (raw === 'true') return true;
    if (raw === 'false') return false;
    return undefined;
  } catch {
    return undefined;
  }
}

function navbarCollapsed(): boolean {
  return storedNavbarCollapsed() ?? false;
}

const listeners = new Set<() => void>();
const chosenListeners = new Set<(value: boolean) => void>();

/** Subscribes to the CHOICE (for the server); returns an unsubscribe. */
export function onNavbarCollapsedChosen(listener: (value: boolean) => void): () => void {
  chosenListeners.add(listener);

  return () => {
    chosenListeners.delete(listener);
  };
}

/** Remembers the menu state and re-renders subscribers. */
export function setNavbarCollapsed(value: boolean): void {
  try {
    globalThis.localStorage?.setItem(StorageKey, String(value));
  } catch {
        // An appearance setting is no reason to break work.
  }

    // ⚠ Copies of the sets: a subscriber may unsubscribe straight from the handler.
  for (const notify of [...listeners]) notify();
  for (const notify of [...chosenListeners]) notify(value);
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/** Whether the menu is collapsed - a subscription that re-renders the component itself. */
export function useNavbarCollapsed(): boolean {
  return useSyncExternalStore(subscribe, navbarCollapsed, navbarCollapsed);
}

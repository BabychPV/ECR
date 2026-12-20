import { useSyncExternalStore } from 'react';
import { theme } from './theme';

/**
 * View density (`ФВ-14.14`, `D-131`).
 *
 * ⚠ Two, not a "configurable scale": three values would have to be checked in
 * every table, and the benefit of a third is zero. `compact` by default —
 * that is an answer to "how many rows do I see without scrolling", not a saving.
 */
export type Density = 'compact' | 'comfortable';

const DensityKey = 'ecr.density';

/**
 * Name of the row-height CSS variable — exactly what `tokens.css` declares.
 *
 * ⚠ A constant, not a literal at the read site: the variable is declared by CSS, read by
 * TypeScript, and verified by a test. Three spellings of the same string would drift
 * silently — and the consequence "no variable" looks like "the height is just that".
 */
export const RowHeightVar = '--ecr-row-height';

/** Table row height for a density, in pixels. */
export function rowHeight(density: Density): number {
  const other = theme.other as { rowHeightCompact: number; rowHeightComfortable: number };

  return density === 'compact' ? other.rowHeightCompact : other.rowHeightComfortable;
}

/**
 * Selected density.
 *
 * ⚠ Reading never fails: in a private window and with blocked site data
 * access to `localStorage` throws, and the app would not start because of
 * a view setting.
 */
export function density(): Density {
  try {
    return globalThis.localStorage?.getItem(DensityKey) === 'comfortable'
      ? 'comfortable'
      : 'compact';
  } catch {
    return 'compact';
  }
}

/**
 * The density the user once chose themselves; `null` — there was no choice.
 *
 * ⚠ Separate from `density()`: that returns the default, and "chose compact" cannot be told from "chose
 * nothing" through it — and whether to transfer
 * the value to the server depends on that (`BE-20`).
 */
export function storedDensity(): Density | null {
  try {
    const raw = globalThis.localStorage?.getItem(DensityKey);
    return raw === 'compact' || raw === 'comfortable' ? raw : null;
  } catch {
    return null;
  }
}

/**
 * Those who need to know about a density CHOICE (`BE-20`: synchronization with the server).
 *
 * ⚠ A registry, not a feature import: `shared` does not know who listens (the same technique
 * as `shared/ui/unsavedSources`).
 */
const chosenListeners = new Set<(value: Density) => void>();

/** Subscribes to the density choice; returns an unsubscribe. */
export function onDensityChosen(listener: (value: Density) => void): () => void {
  chosenListeners.add(listener);

  return () => {
    chosenListeners.delete(listener);
  };
}

/** Remembers the density choice. */
export function setDensity(value: Density): void {
  try {
    globalThis.localStorage?.setItem(DensityKey, value);
  } catch {
    // A view setting is no reason to break the work.
  }

  for (const notify of [...chosenListeners]) notify(value);
}

/** Those who need to repaint when the density changed. */
const listeners = new Set<() => void>();

/**
 * Applies the density to the document.
 *
 * ⛔ Via a CSS variable, not by re-rendering each table. Density affects
 * absolutely all views; skipping it in one of fifteen would mean the screen
 * "almost" switched — and that is noticeably worse than if it had not switched at all.
 *
 * ⛔ `UI-03`: there was ALSO an inline write of `--ecr-row-height` on `<html>`
 * from the `rowHeight()` value. It was removed deliberately, and this is not a simplification. Inline
 * wins the cascade in any case, so the real source of the height was the number
 * from `theme.ts`, and the three `tokens.css` variables remained decoration: `--ecr-ctl-height`
 * and `--ecr-rail-item` were switched by the attribute, but `--ecr-row-height` was not.
 * The consequence is worse than sloppiness: remove the declaration from `tokens.css` and nothing
 * would change, i.e. no test would have seen the vanished variable.
 *
 * ⚠ Now there is exactly one source — `tokens.css`, and `rowHeight()` remains
 * a fallback value for an environment where the stylesheet is not loaded
 * (a unit test without `main.tsx`). That the two sources do not diverge
 * is checked by a separate test, not by hope.
 */
export function applyDensity(value: Density): void {
  document.documentElement.dataset['ecrDensity'] = value;

  // ⚠ A copy of the set: a subscriber is allowed to unsubscribe right from the handler
  // (`useSyncExternalStore` does exactly this on unmount).
  for (const notify of [...listeners]) notify();
}

/**
 * Row height AS THE BROWSER COMPUTED IT; `null` — there is no variable at all.
 *
 * ⛔ `null`, not a "reasonable default". A missing variable and a correct height are two
 * different facts, and a function that answers the first with the second makes the check
 * blind: the test would measure a number it prompted itself. `expectFocusRing`
 * already got burned on exactly this (a 0.00 % difference read as "the ring is there").
 * The fallback value is the CALLER's decision, and it is visible at the call site.
 */
export function measuredRowHeight(): number | null {
  if (typeof document === 'undefined') return null;

  const raw = getComputedStyle(document.documentElement).getPropertyValue(RowHeightVar).trim();
  const px = /^(\d+(?:\.\d+)?)px$/.exec(raw);

  return px === null ? null : Number(px[1]);
}

function subscribeDensity(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

function rowHeightSnapshot(): number {
  // ⚠ The fallback value is right here: in a unit test without `tokens.css` there is no
  // variable, and a grid with `rowSize={NaN}` would not draw a single row. In
  // the app the stylesheet is always there (`main.tsx`), so in the product the
  // first half of the expression works.
  return measuredRowHeight() ?? rowHeight(density());
}

/**
 * Row height for a component that must repaint on switching.
 *
 * ⛔ Needed not by everyone but by those who take the height as a NUMBER rather than via CSS: RevoGrid
 * computes virtualization itself and accepts `rowSize` as a prop. An ordinary table reads
 * the same variable through style and is repainted by the browser without React —
 * subscribing it to this would be an extra render on every screen.
 *
 * ⚠ The snapshot is a number (a primitive), so `useSyncExternalStore` will not loop on
 * reference comparison.
 */
export function useRowHeight(): number {
  return useSyncExternalStore(subscribeDensity, rowHeightSnapshot, rowHeightSnapshot);
}

/**
 * Selected density — a subscription that repaints the component by itself.
 *
 * ⚠ The same registry (`subscribeDensity`) as in `useRowHeight()`: both
 * read the same `applyDensity()` event, only the snapshot differs (the value versus
 * pixels). A component that needs the VALUE itself (`Density`) —
 * the switch in `UserMenu` — previously had no way to subscribe and instead
 * re-read the state through a forced remount (`key={generation}`) from
 * the parent: that hack unmounted the entire `UserMenu` subtree whenever
 * the density arrived from outside (the server, `BE-20`), and lost the open state
 * of `Menu`. This subscription reads the value directly, without a remount.
 */
export function useDensity(): Density {
  return useSyncExternalStore(subscribeDensity, density, density);
}

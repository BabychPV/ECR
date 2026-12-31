import { useSyncExternalStore } from 'react';
import { applyDensity, density } from './preferences';

/**
 * Text size (`ux-inspector-textsize-required` AC-1): three standard ones - "A / A+ / A++".
 *
 * ⚠ One root attribute `data-ecr-text-size` on `<html>`: `tokens.css` switches
 * `--mantine-scale` (all Mantine sizes - fonts, paddings, controls) and
 * the grid row heights. No per-component overrides.
 * A mirror of `density` (`preferences.ts`): a local cache of the first render, the server value
 * (`textSize`, `BE-20`) wins.
 */
export type TextSize = 'normal' | 'large' | 'xlarge';

/** How much larger the text is: `--mantine-scale` of `tokens.css`, for widths that are counted from letters. */
export const TextScale: Readonly<Record<TextSize, number>> = { normal: 1, large: 1.15, xlarge: 1.3 };

export const TextSizes: readonly TextSize[] = ['normal', 'large', 'xlarge'];

/** Setting key on the server. */
export const TextSizePreferenceKey = 'textSize';

const TextSizeKey = 'ecr.textSize';

export function isTextSize(value: unknown): value is TextSize {
  return value === 'normal' || value === 'large' || value === 'xlarge';
}

/** The chosen size; without a choice - `normal`. Reading never fails (private window). */
export function textSize(): TextSize {
  return storedTextSize() ?? 'normal';
}

/** The size the person once chose; `null` - there was no choice (this decides whether to carry it over to the server). */
export function storedTextSize(): TextSize | null {
  try {
    const raw = globalThis.localStorage?.getItem(TextSizeKey);
    return isTextSize(raw) ? raw : null;
  } catch {
    return null;
  }
}

const chosenListeners = new Set<(value: TextSize) => void>();

/** Subscribes to the size CHOICE (synchronization with the server); returns an unsubscribe. */
export function onTextSizeChosen(listener: (value: TextSize) => void): () => void {
  chosenListeners.add(listener);

  return () => {
    chosenListeners.delete(listener);
  };
}

/** Remembers the size choice. */
export function setTextSize(value: TextSize): void {
  try {
    globalThis.localStorage?.setItem(TextSizeKey, value);
  } catch {
        // An appearance setting is no reason to break work.
  }

  for (const notify of [...chosenListeners]) notify(value);
}

const listeners = new Set<() => void>();

/** Applies the size to the document (root attribute; the rest is done by `tokens.css`). */
export function applyTextSize(value: TextSize): void {
  document.documentElement.dataset['ecrTextSize'] = value;

    // ⚠ The row height also depends on the text size: RevoGrid takes it as a NUMBER (`useRowHeight`),
    // and the density subscribers are the same ones, so we "apply" density again so they re-read.
  applyDensity(density());

  for (const notify of [...listeners]) notify();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);

  return () => {
    listeners.delete(listener);
  };
}

/** Subscription to the size for a component (the switcher). */
export function useTextSize(): TextSize {
  return useSyncExternalStore(subscribe, textSize, textSize);
}

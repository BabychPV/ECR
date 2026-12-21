/**
 * The size of a window that the person can maximize or drag by the corner (`ResizableModal`, P44).
 *
 * ⚠ Pure logic separate from the component: Mantine rendering in jsdom is expensive (`D1-12`), and the limits,
 * the key step and storage reading are exactly what breaks silently (the window «jumps» off screen or
 * forgets its size). Here everything is verified without any rendering.
 *
 * ⛔ `localStorage` is only a convenience of one browser (like column widths before D-201): it may not
 * exist (private window, blocked site data), and access itself can throw `SecurityError`. So
 * EVERY read and write is in `try/catch`, and without storage the window simply opens at the normal size.
 */

/** Normal size (as set by the screen), full screen, or dragged by hand. */
export type ModalSize =
  | { readonly mode: 'normal' }
  | { readonly mode: 'full' }
  | { readonly mode: 'custom'; readonly width: number; readonly height: number };

/** Window width and height in pixels. */
export interface Box {
  readonly width: number;
  readonly height: number;
}

/** The smallest window in which a form with an editor still fits. */
export const MinWidth = 480;
export const MinHeight = 320;

/** The arrow step on the handle and the step with `Shift`. */
export const KeyStep = 16;
export const KeyStepLarge = 64;

/**
 * The fraction of the screen a window may take: Mantine leaves `5vw`/`5dvh` on each side
 * (`--modal-x-offset`, `--modal-y-offset`), and a larger window would be clipped by `max-height` anyway.
 */
const ViewportShare = 0.9;

export const NormalSize: ModalSize = { mode: 'normal' };

/** Size limits for the current screen; on a small screen the minimum is no greater than the maximum. */
export function sizeLimits(viewport: Box): { readonly min: Box; readonly max: Box } {
  const max = {
    width: Math.max(1, Math.floor(viewport.width * ViewportShare)),
    height: Math.max(1, Math.floor(viewport.height * ViewportShare)),
  };

  return {
    min: { width: Math.min(MinWidth, max.width), height: Math.min(MinHeight, max.height) },
    max,
  };
}

/** A size within the screen and the minimum. */
export function clampBox(box: Box, viewport: Box): Box {
  const { min, max } = sizeLimits(viewport);

  return {
    width: Math.round(Math.min(max.width, Math.max(min.width, box.width))),
    height: Math.round(Math.min(max.height, Math.max(min.height, box.height))),
  };
}

/**
 * The new size after a key press on the handle; `null` - the key is not about size.
 *
 * Left/right arrows - width, up/down - height (like dragging the bottom-right corner).
 */
export function keyResize(box: Box, key: string, large: boolean, viewport: Box): Box | null {
  const step = large ? KeyStepLarge : KeyStep;

  switch (key) {
    case 'ArrowRight':
      return clampBox({ width: box.width + step, height: box.height }, viewport);
    case 'ArrowLeft':
      return clampBox({ width: box.width - step, height: box.height }, viewport);
    case 'ArrowDown':
      return clampBox({ width: box.width, height: box.height + step }, viewport);
    case 'ArrowUp':
      return clampBox({ width: box.width, height: box.height - step }, viewport);
    default:
      return null;
  }
}

/**
 * The size while dragging the corner.
 *
 * ⚠ The Mantine window is horizontally centered: it widens on both sides, so the corner follows the cursor
 * only when the width grows by a DOUBLE offset. Vertically the window is pinned to the top and grows
 * downward if it is not centered (`centered`) - then also a double one.
 */
export function dragResize(start: Box, dx: number, dy: number, centered: boolean, viewport: Box): Box {
  return clampBox(
    { width: start.width + dx * 2, height: start.height + dy * (centered ? 2 : 1) },
    viewport,
  );
}

/** Storage key for the window kind. */
export function storageKey(sizeKey: string): string {
  return `ecr.modalSize.${sizeKey}`;
}

/** The storage, if it exists and access to it does not throw. */
function storage(): Storage | null {
  try {
    return globalThis.localStorage ?? null;
  } catch {
    return null;
  }
}

/** Parsing the saved value; anything unclear - the normal size. */
export function parseSize(raw: string | null): ModalSize {
  if (raw === null) return NormalSize;

  try {
    const value: unknown = JSON.parse(raw);
    if (typeof value !== 'object' || value === null) return NormalSize;

    const { mode, width, height } = value as { mode?: unknown; width?: unknown; height?: unknown };
    if (mode === 'full') return { mode: 'full' };

    if (
      mode === 'custom' &&
      typeof width === 'number' &&
      typeof height === 'number' &&
      Number.isFinite(width) &&
      Number.isFinite(height) &&
      width > 0 &&
      height > 0
    ) {
      return { mode: 'custom', width: Math.round(width), height: Math.round(height) };
    }
  } catch {
    // A corrupted string is the same as its absence.
  }

  return NormalSize;
}

/** The last size of this window kind; without storage - normal. */
export function readSize(sizeKey: string): ModalSize {
  try {
    return parseSize(storage()?.getItem(storageKey(sizeKey)) ?? null);
  } catch {
    return NormalSize;
  }
}

/**
 * Remembers the size. The normal size erases the entry: «Collapse» is the reset.
 *
 * ⚠ A write failure (full storage, a ban) is silent on purpose: the size is a convenience,
 * and an error about it in the middle of working on a formula would weigh more than the convenience itself.
 */
export function writeSize(sizeKey: string, size: ModalSize): void {
  try {
    const target = storage();
    if (target === null) return;

    if (size.mode === 'normal') target.removeItem(storageKey(sizeKey));
    else target.setItem(storageKey(sizeKey), JSON.stringify(size));
  } catch {
    // See the comment above the function.
  }
}

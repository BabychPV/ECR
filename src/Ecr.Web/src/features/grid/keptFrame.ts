/**
 * F49: after a click beside the table the library forgets its selection and takes the frame off, while the cells stay chosen for Ctrl+C and
 * Ctrl+V. This draws a frame of its own in the same place.
 *
 * The library does lose its selection: kept (`preventDefault` on `beforefocuslost`), its listeners on `document` would let Delete and Ctrl+V
 * pressed anywhere on the page act on the table.
 *
 * The frame is seen only where Ctrl+C gives these cells: the focus is in the block of the table (its toolbar, its bars), not in a field. It
 * goes for good with the next selection in any table and when the cells under it get another size or number (columns, rows, density, frozen
 * columns).
 */

/** The block whose copy and paste belong to this table: the container of the grid with its toolbar and bars. */
const blockOf = (node: HTMLElement): HTMLElement => node.parentElement ?? node;

/** Ctrl+C gives the cells of this table: the focus is in its block and not in a field (as `isTextField` of the copy). */
function copies(node: HTMLElement): boolean {
  const active = document.activeElement;

  return blockOf(node).contains(active) && (active?.closest('input,textarea,select,[contenteditable="true"]') ?? null) === null;
}

const sizeOf = (layer: HTMLElement): string => `${String(layer.offsetWidth)}x${String(layer.offsetHeight)}`;

export function installKeptFrame(node: HTMLElement): () => void {
  let frame: HTMLElement | null = null;
  let size = '';
  // The first call only tells the size it starts with.
  const sizes = new ResizeObserver(() => {
    const layer = frame?.parentElement ?? null;
    if (layer === null || sizeOf(layer) !== size) drop();
  });

  function drop(): void {
    sizes.disconnect();
    frame?.remove();
    frame = null;
  }

  const show = (): void => {
    // Not by `hidden`: the library sets it on every child of its layer that is not its own.
    if (frame !== null) frame.style.display = copies(node) ? 'block' : 'none';
  };
  const onLost = (): void => {
    // Before the library empties its store: its own frame is still there. An open editor has none, and nothing is chosen under it.
    const own = node.querySelector<HTMLElement>('.selection-border-range');
    const layer = own?.parentElement ?? null;
    if (own === null || layer === null) return;

    drop();
    const { left, top, width, height } = own.style;
    frame = document.createElement('div');
    frame.className = 'ecr-kept-frame';
    frame.setAttribute('aria-hidden', 'true');
    Object.assign(frame.style, {
      position: 'absolute', left, top, width, height, zIndex: '9', pointerEvents: 'none', boxShadow: 'inset 0 0 0 1px var(--mantine-color-dimmed)',
    });
    layer.append(frame);
    size = sizeOf(layer);
    sizes.observe(layer);
    show();
  };

  node.addEventListener('beforefocuslost', onLost);
  // In any table: the keys act on the last one chosen.
  document.addEventListener('focuscell', drop);
  document.addEventListener('setrange', drop);
  document.addEventListener('focusin', show);
  document.addEventListener('focusout', show);

  return () => {
    drop();
    node.removeEventListener('beforefocuslost', onLost);
    document.removeEventListener('focuscell', drop);
    document.removeEventListener('setrange', drop);
    document.removeEventListener('focusin', show);
    document.removeEventListener('focusout', show);
  };
}

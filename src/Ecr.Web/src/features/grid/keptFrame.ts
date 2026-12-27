/**
 * F49: after a click beside the table the library forgets its selection and takes the frame off, while the cells stay chosen for Ctrl+C and
 * Ctrl+V. This draws a frame of its own in the same place.
 *
 * The library does lose its selection: kept (`preventDefault` on `beforefocuslost`), its listeners on `document` would let Delete and Ctrl+V
 * pressed anywhere on the page act on the table.
 *
 * The frame is seen only where Ctrl+C gives these cells: in the block of the table (its toolbar, its bars, their menus), not in a field. While
 * another table is used it waits; it goes for good with the next choice in this one and when the cells under it get another size or number
 * (columns, rows, density, frozen columns).
 */
import { CellsChosenEvent } from './selection';

/** Where Ctrl+C goes: to the focus, and with nothing in focus to the text the person clicked. */
function copyTarget(): Element | null {
  const active = document.activeElement;
  if (active !== null && active !== document.body) return active;
  const caret = document.getSelection()?.focusNode ?? null;

  return caret instanceof Element ? caret : (caret?.parentElement ?? null);
}

/** Ctrl+C gives the cells of this table: it goes to the block (the container of the grid with its toolbar and bars) and not to a field. */
function copies(node: HTMLElement): boolean {
  const target = copyTarget();
  // As `isTextField` of the copy.
  if (target === null || target.closest('input,textarea,select,[contenteditable="true"]') !== null) return false;
  const block = node.parentElement ?? node;
  if (block.contains(target)) return true;

  // A menu of the toolbar stands elsewhere in the page; React sends its copy to the block.
  return Array.from(block.querySelectorAll('[aria-controls]')).some((opener) => document.getElementById(opener.getAttribute('aria-controls') ?? '')?.contains(target) === true);
}

/** Other cells of this table are chosen: by the person, or by the code. */
const Chosen = ['focuscell', 'setrange', CellsChosenEvent];
/** Ctrl+C may go elsewhere now. */
const Moved = ['focusin', 'focusout', 'selectionchange'];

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
  for (const chosen of Chosen) node.addEventListener(chosen, drop);
  for (const moved of Moved) document.addEventListener(moved, show);

  return () => {
    drop();
    node.removeEventListener('beforefocuslost', onLost);
    for (const chosen of Chosen) node.removeEventListener(chosen, drop);
    for (const moved of Moved) document.removeEventListener(moved, show);
  };
}

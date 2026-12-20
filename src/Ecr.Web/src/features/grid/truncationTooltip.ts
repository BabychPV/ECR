import './truncationTooltip.css';

/**
 * Full-text tooltip for TRUNCATED headers, group bands and cells of the document grid.
 *
 * Human's words (11.11): "add tooltips for documents when something is not fully displayed;
 * the solution must be performant … I meant headers and cells" (document 96, table 3.00:
 * «Stat…», «Description of equi…», «Rot…»).
 *
 * ⛔ Performance is a condition, not a wish. Therefore:
 * - no component or listener per cell: a FIXED set of delegated listeners is placed on the grid root
 *   (`pointerover`, `pointerout`, `pointerdown`, `focusin`, `focusout`, `scroll` in the capture
 *   phase) - regardless of the number of cells;
 * - no layout reads during rendering or scrolling: `scrollWidth`/`clientWidth` and
 *   `getBoundingClientRect` are read only at the moment of SHOWING and only for the one cell under
 *   the mouse or focus (after ~350 ms of hover or at once on keyboard focus);
 * - ONE shared tooltip node (a plain `div`, without Mantine and `floating-ui` - route budget `D-132`).
 *
 * What counts as text: the boundary is a RevoGrid cell (`.rgCell`, `.rgHeaderCell`); the element
 * under the cursor and its ancestors up to the boundary inclusive are checked, and the first truncated one (`scrollWidth > clientWidth`) gives
 * the text. For keyboard focus - the cell itself, then its descendants. Buttons and screen-reader-only
 * labels (`.ecr-header-sr`, except the ", " separators) are not part of the text.
 *
 * ⚠ Cell `title` ("required column" hint, row attention reason): while our tooltip is visible,
 * the attribute is removed and its text becomes a second dimmed line - otherwise the browser would show a SECOND
 * tooltip on top. After hiding, the attribute is restored unless the grid rewrote it in the meantime.
 *
 * ⚠ a11y: `role="tooltip"`, not focusable. A screen reader hears the full cell text anyway (truncation is only
 * visual), so `aria-describedby` is not set - otherwise the text would be read twice. Escape hides;
 * hovering the tooltip itself keeps it (WCAG 1.4.13).
 */

/** Show delay on hover, ms. On keyboard focus - no delay. */
export const TruncationTooltipDelayMs = 350;

/** Focus that follows a mouse press is not "keyboard": the tooltip is shown there by hover. */
const PointerFocusWindowMs = 500;

/** Text search boundary: a RevoGrid data cell and header cell (column or group). */
const CellSelector = '.rgCell, .rgHeaderCell';

/** Attribute for `line-clamp` text: for it truncation is also checked by height. */
export const ClampAttribute = 'data-truncation-clamp';

/** How many cell descendants are checked on focus (cell content is shallow; the limit guards against pathologies). */
const MaxFocusCandidates = 16;

/** Tooltip margin from the window edges, px. */
const ViewportGap = 8;

const SeparatorPattern = /^[\s\p{P}]*$/u;

/** Text a person sees: without buttons and screen-reader-only labels (the ", " separators remain). */
export function displayedText(element: Element): string {
  const walker = element.ownerDocument.createTreeWalker(element, NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT, {
    acceptNode(node: Node): number {
      if (node.nodeType === Node.TEXT_NODE) return NodeFilter.FILTER_ACCEPT;
      const el = node as Element;
      if (el.tagName === 'BUTTON') return NodeFilter.FILTER_REJECT;
      if (el.classList.contains('ecr-header-sr') && !SeparatorPattern.test(el.textContent ?? '')) return NodeFilter.FILTER_REJECT;

      return NodeFilter.FILTER_SKIP;
    },
  });
  let text = '';

  for (let node = walker.nextNode(); node !== null; node = walker.nextNode()) text += node.nodeValue ?? '';

  return text.replace(/\s+/g, ' ').trim();
}

/** Whether the element's text is truncated. Reads layout - called only at show time. */
export function isTruncated(element: HTMLElement): boolean {
  if (element.classList.contains('ecr-header-sr')) return false;
  const width = element.clientWidth;
  // A hidden screen-reader label (1x1 px with `clip`) is also "overflowing", but is not visible at all.
  if (width <= 2) return false;
  if (element.scrollWidth - width > 1) return true;

  return element.hasAttribute(ClampAttribute) && element.scrollHeight - element.clientHeight > 1;
}

type Via = 'pointer' | 'focus';

interface Shown {
  readonly cell: Element;
  readonly via: Via;
  readonly stashed: readonly (readonly [Element, string])[];
}

/**
 * Attaches truncated-text tooltips to the grid root.
 *
 * @param root ancestor of `revo-grid` (cell events bubble up to it).
 * @returns teardown function: removes the listeners and the tooltip node.
 */
export function installTruncationTooltip(root: HTMLElement): () => void {
  const doc = root.ownerDocument;
  const view = doc.defaultView ?? window;
  let tip: HTMLDivElement | null = null;
  let timer: ReturnType<typeof setTimeout> | null = null;
  let pending: { cell: Element; target: Element } | null = null;
  let shown: Shown | null = null;
  let lastPointerDown = Number.NEGATIVE_INFINITY;
  /**
   * Where the pointer was in the LAST mouse event. ⛔ The browser sends `pointerover`/`pointerout` even for a STATIONARY mouse when the layout
   * under it changes (a keyboard focus move repaints the cell/header under the cursor). Such an event is not movement, and
   * it does not hide a tooltip shown by keyboard focus (e2e `gridTooltip.spec.ts`: arrow after a click - the tooltip
   * appeared and vanished in ~3 ms from `pointerover` on `header-content` under the cursor).
   */
  let lastPointer: { x: number; y: number } | null = null;

  const pointerMoved = (event: Event): boolean => {
    const { clientX: x, clientY: y } = event as MouseEvent;
    const moved = lastPointer === null || lastPointer.x !== x || lastPointer.y !== y;
    lastPointer = { x, y };

    return moved;
  };

  const cellOf = (target: EventTarget | null): Element | null => {
    if (!(target instanceof Element)) return null;
    const cell = target.closest(CellSelector);

    return cell !== null && root.contains(cell) ? cell : null;
  };

  const cancelPending = (): void => {
    if (timer !== null) clearTimeout(timer);
    timer = null;
    pending = null;
  };

  const onWindowKey = (event: KeyboardEvent): void => {
    if (event.key === 'Escape') hide();
  };
  const onWindowMove = (): void => hide();

  function hide(): void {
    cancelPending();
    if (shown === null) return;

    for (const [element, title] of shown.stashed) {
      // The grid may have repainted the cell with a new `title` in the meantime - we do not overwrite it.
      if (!element.hasAttribute('title')) element.setAttribute('title', title);
    }
    shown = null;
    if (tip !== null) tip.hidden = true;
    doc.removeEventListener('keydown', onWindowKey, true);
    view.removeEventListener('scroll', onWindowMove, true);
    view.removeEventListener('resize', onWindowMove);
  }

  const tipNode = (): HTMLDivElement => {
    if (tip !== null) return tip;
    tip = doc.createElement('div');
    tip.className = 'ecr-trunc-tip';
    tip.setAttribute('role', 'tooltip');
    tip.setAttribute('data-truncation-tooltip', '');
    tip.hidden = true;
    // Hovering the tooltip itself keeps it; leaving it to anything but the same cell hides it.
    tip.addEventListener('pointerleave', (event) => {
      if (shown === null) return;
      const next = (event as MouseEvent).relatedTarget;
      if (next instanceof Node && shown.cell.contains(next)) return;
      hide();
    });
    doc.body.appendChild(tip);

    return tip;
  };

  const pick = (cell: Element, target: Element, via: Via): HTMLElement | null => {
    for (let el: Element | null = target; el !== null; el = el === cell ? null : el.parentElement) {
      if (el instanceof HTMLElement && isTruncated(el)) return el;
    }
    if (via !== 'focus' || target !== cell) return null;

    const descendants = cell.querySelectorAll<HTMLElement>('*');
    for (let i = 0; i < descendants.length && i < MaxFocusCandidates; i += 1) {
      const el = descendants[i];
      if (el !== undefined && isTruncated(el)) return el;
    }

    return null;
  };

  const show = (cell: Element, target: Element, via: Via): void => {
    cancelPending();
    if (!cell.isConnected) return;
    // An open editor in the cell - the person sees and edits the full value.
    if (cell.querySelector('input, textarea, select') !== null) return;

    const element = pick(cell, target, via);
    if (element === null) return;
    const text = displayedText(element);
    if (text === '') return;

    const stashed: [Element, string][] = [];
    for (let el: Element | null = target; el !== null; el = el === cell ? null : el.parentElement) {
      const title = el.getAttribute('title');
      if (title !== null) {
        stashed.push([el, title]);
        el.removeAttribute('title');
      }
    }
    const extra = [...new Set(stashed.map(([, title]) => title.trim()))].filter((title) => title !== '' && title !== text);

    const node = tipNode();
    node.textContent = text;
    if (extra.length > 0) {
      const line = doc.createElement('span');
      line.className = 'ecr-trunc-tip-extra';
      line.textContent = extra.join(' · ');
      node.appendChild(line);
    }

    // Layout is read here and only here: one cell plus the tooltip node itself.
    const box = element.getBoundingClientRect();
    node.style.left = '0px';
    node.style.top = '0px';
    node.hidden = false;
    const width = node.offsetWidth;
    const height = node.offsetHeight;
    const vw = view.innerWidth;
    const vh = view.innerHeight;
    const left = Math.max(ViewportGap, Math.min(box.left, vw - width - ViewportGap));
    // Right under the cell (the mouse moves onto the tooltip without touching a neighbour); if it does not fit - above it.
    let top = box.bottom;
    if (top + height > vh - ViewportGap) top = box.top - height;
    top = Math.max(ViewportGap, top);
    node.style.left = `${String(Math.round(left))}px`;
    node.style.top = `${String(Math.round(top))}px`;

    shown = { cell, via, stashed };
    doc.addEventListener('keydown', onWindowKey, true);
    view.addEventListener('scroll', onWindowMove, true);
    view.addEventListener('resize', onWindowMove);
  };

  const onPointerOver = (event: Event): void => {
    if ((event as PointerEvent).pointerType === 'touch') return;
    // A keyboard-shown tooltip is held only by real mouse movement, not by layout repainted under a stationary cursor.
    if (!pointerMoved(event) && shown !== null && shown.via === 'focus') return;
    const target = event.target;
    const cell = cellOf(target);

    if (cell === null || !(target instanceof Element)) {
      hide();
      return;
    }
    if (shown !== null && shown.cell === cell) return;
    if (pending !== null && pending.cell === cell) {
      pending.target = target;
      return;
    }

    hide();
    pending = { cell, target };
    timer = setTimeout(() => {
      const next = pending;
      timer = null;
      pending = null;
      if (next !== null) show(next.cell, next.target, 'pointer');
    }, TruncationTooltipDelayMs);
  };

  const onPointerOut = (event: Event): void => {
    const next = (event as MouseEvent).relatedTarget;
    const cell = cellOf(event.target);
    if (cell !== null && next instanceof Node && cell.contains(next)) return;
    if (tip !== null && next instanceof Node && tip.contains(next)) return;

    if (pending !== null && pending.cell === cell) cancelPending();
    if (shown !== null && shown.via === 'pointer' && shown.cell === cell) hide();
  };

  const onPointerDown = (event: Event): void => {
    pointerMoved(event);
    lastPointerDown = Date.now();
    hide();
  };

  const onFocusIn = (event: Event): void => {
    const cell = cellOf(event.target);
    if (cell === null) {
      hide();
      return;
    }
    if (Date.now() - lastPointerDown < PointerFocusWindowMs) return;
    if (shown !== null && shown.cell === cell) return;

    hide();
    show(cell, cell, 'focus');
  };

  const onFocusOut = (event: Event): void => {
    if (shown === null || shown.via !== 'focus') return;
    const next = (event as FocusEvent).relatedTarget;
    if (next instanceof Node && shown.cell.contains(next)) return;
    hide();
  };

  const onScroll = (): void => hide();

  root.addEventListener('pointerover', onPointerOver);
  root.addEventListener('pointerout', onPointerOut);
  root.addEventListener('pointerdown', onPointerDown, true);
  root.addEventListener('focusin', onFocusIn);
  root.addEventListener('focusout', onFocusOut);
  root.addEventListener('scroll', onScroll, { capture: true, passive: true });

  return () => {
    hide();
    root.removeEventListener('pointerover', onPointerOver);
    root.removeEventListener('pointerout', onPointerOut);
    root.removeEventListener('pointerdown', onPointerDown, true);
    root.removeEventListener('focusin', onFocusIn);
    root.removeEventListener('focusout', onFocusOut);
    root.removeEventListener('scroll', onScroll, { capture: true });
    tip?.remove();
    tip = null;
  };
}

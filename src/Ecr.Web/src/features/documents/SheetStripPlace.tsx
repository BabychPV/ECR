import { useEffect, useLayoutEffect, useRef, useState, type JSX, type ReactNode } from 'react';
import { createPortal } from 'react-dom';

/** The elements the strip and the scroll of its table are drawn into. They are made once and only change their place in the page. */
export interface StripNodes {
  readonly bar: HTMLElement;
  readonly scroll: HTMLElement;
  /** The place of the strip while no grid holds it. */
  home: HTMLElement | null;
  /** A button or a finger is down on the strip: it stays where it is until the click has come. */
  pressed: boolean;
  /** The move that waits for the end of the press. */
  waiting: (() => void) | null;
}

/** After the end of a press, in ms: the click of a finger comes a little later than the release. */
const ClickComes = 100;

/** An element without a box of its own: its content is laid out as if it stood in the parent. */
function bare(): HTMLElement {
  const node = document.createElement('div');
  node.style.display = 'contents';
  return node;
}

/**
 * F397: under the page until the grid has loaded, in the panel of the grid after that. Rendered in two places, the tabs were new elements in the second
 * one, and a click that fell between was lost.
 */
export function useStripNodes(): StripNodes {
  const [nodes] = useState<StripNodes>(() => ({ bar: bare(), scroll: bare(), home: null, pressed: false, waiting: null }));

  useEffect(() => {
    let timer: number | undefined;
    const down = (): void => {
      window.clearTimeout(timer);
      nodes.pressed = true;
    };
    const up = (): void => {
      if (!nodes.pressed) return;
      window.clearTimeout(timer);
      timer = window.setTimeout(() => {
        nodes.pressed = false;
        nodes.waiting?.();
        nodes.waiting = null;
      }, ClickComes);
    };
    nodes.bar.addEventListener('pointerdown', down);
    window.addEventListener('pointerup', up);
    window.addEventListener('pointercancel', up);
    return () => {
      window.clearTimeout(timer);
      nodes.pressed = false;
      nodes.bar.removeEventListener('pointerdown', down);
      window.removeEventListener('pointerup', up);
      window.removeEventListener('pointercancel', up);
    };
  }, [nodes]);

  return nodes;
}

/**
 * Moves the strip with its focus and the scroll of its tabs. `moveBefore` keeps both; a browser without it takes the element out and puts it in again.
 * ⛔ Either way the browser gives no click to a press that began before the move: the way into the panel waits for its end.
 */
function move(node: HTMLElement, place: HTMLElement): void {
  if (node.parentElement === place) return;
  const focused = node.contains(document.activeElement) ? (document.activeElement as HTMLElement) : null;
  const tabs = node.querySelector('[role="tablist"]');
  const scrolled = tabs?.scrollLeft ?? 0;
  const parent = place as HTMLElement & { moveBefore?: (child: Node, before: Node | null) => void };

  // It refuses an element that is not in the page yet.
  if (parent.moveBefore !== undefined && node.isConnected && parent.isConnected) parent.moveBefore(node, null);
  else parent.appendChild(node);

  if (tabs !== null && tabs.scrollLeft !== scrolled) tabs.scrollLeft = scrolled;
  if (focused !== null && document.activeElement !== focused) focused.focus({ preventScroll: true });
}

/** The place under the page, and the strip itself, drawn once wherever it stands. */
export function SheetStripHome({ nodes, children }: { readonly nodes: StripNodes; readonly children: ReactNode }): JSX.Element {
  const place = useRef<HTMLDivElement>(null);

  useLayoutEffect(() => {
    nodes.home = place.current;
    // The panel of a grid that came with the page has taken the strip already.
    if (place.current !== null && !nodes.bar.isConnected) move(nodes.bar, place.current);
    return () => {
      nodes.home = null;
    };
  }, [nodes]);

  return (
    <>
      <div ref={place} style={{ display: 'contents' }} />
      {createPortal(children, nodes.bar)}
    </>
  );
}

/** The place in the panel of the grid: the strip stands here as long as the panel is there. */
export function SheetStripInPanel({ nodes, scroll }: { readonly nodes: StripNodes; readonly scroll: ReactNode }): JSX.Element {
  const place = useRef<HTMLDivElement>(null);

  useLayoutEffect(() => {
    const here = place.current;
    const enter = (): void => {
      if (here !== null) move(nodes.bar, here);
    };
    if (nodes.pressed) nodes.waiting = enter;
    else enter();
    return () => {
      if (nodes.waiting === enter) nodes.waiting = null;
      // Before React takes the panel away, and the strip with it.
      if (nodes.home !== null && nodes.bar.parentElement === here) move(nodes.bar, nodes.home);
    };
  }, [nodes]);

  return (
    <>
      <div ref={place} style={{ display: 'contents' }} />
      {createPortal(scroll, nodes.scroll)}
    </>
  );
}

/** Where the scroll of the table stands in the strip. */
export function StripScrollPlace({ nodes }: { readonly nodes: StripNodes }): JSX.Element {
  const place = useRef<HTMLDivElement>(null);

  useLayoutEffect(() => {
    place.current?.appendChild(nodes.scroll);
  }, [nodes]);

  return <div ref={place} style={{ display: 'contents' }} />;
}

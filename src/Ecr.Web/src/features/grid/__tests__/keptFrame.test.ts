import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { installKeptFrame } from '../keptFrame';

/** F49: what ends the frame of the chosen cells. Where it stands and what is copied is seen in a browser (`gridFrozenColumns.spec.ts`). */
let resized: () => void = () => undefined;
let remove: () => void = () => undefined;
let width = 400;

const frames = (): NodeListOf<HTMLElement> => document.querySelectorAll<HTMLElement>('.ecr-kept-frame');
const seen = (): boolean => frames()[0]?.style.display === 'block';
const send = (selector: string, name: string): void => { document.querySelector(selector)?.dispatchEvent(new CustomEvent(name, { bubbles: true })); };

beforeEach(() => {
  width = 400;
  vi.stubGlobal('ResizeObserver', class {
    constructor(callback: () => void) { resized = callback; }
    observe(): void { /* told by hand */ }
    disconnect(): void { /* nothing is held */ }
  });
  document.body.innerHTML = `
    <div><button id="tool"></button><input id="field" /><select id="list"></select><div id="grid"><div id="layer"><div class="selection-border-range" style="left: 140px; top: 28px; width: 280px; height: 56px"></div></div></div></div>
    <div id="other"></div><button id="outside"></button>`;
  Object.defineProperty(document.querySelector('#layer'), 'offsetWidth', { get: () => width });
  remove = installKeptFrame(document.querySelector('#grid') as HTMLElement);
  document.querySelector<HTMLElement>('#tool')?.focus();
  send('#layer', 'beforefocuslost');
});

afterEach(() => {
  remove();
  vi.unstubAllGlobals();
  document.body.innerHTML = '';
});

describe('installKeptFrame (F49)', () => {
  it('stands where the frame of the grid stood, and is not read aloud', () => {
    expect(frames()).toHaveLength(1);
    const { left, top, width: w, height, pointerEvents } = (frames()[0] as HTMLElement).style;
    expect([left, top, w, height, pointerEvents]).toEqual(['140px', '28px', '280px', '56px', 'none']);
    expect(frames()[0]?.getAttribute('aria-hidden')).toBe('true');
  });

  it('is seen only with the focus in the block of the table', () => {
    expect(seen()).toBe(true);
    for (const elsewhere of ['#outside', '#field', '#list']) {
      document.querySelector<HTMLElement>(elsewhere)?.focus();
      expect(seen(), elsewhere).toBe(false);
    }
    document.querySelector<HTMLElement>('#tool')?.focus();
    expect(seen()).toBe(true);
  });

  it.each(['focuscell', 'setrange'])('goes with the next choice in another table (%s)', (name) => {
    send('#other', name);
    expect(frames()).toHaveLength(0);
  });

  it('goes when the cells get another size, and not at the first word of the observer', () => {
    resized();
    expect(frames()).toHaveLength(1);
    width = 520;
    resized();
    expect(frames()).toHaveLength(0);
  });

  it('stays one after twenty clicks and goes with the table', () => {
    for (let i = 0; i < 20; i++) send('#layer', 'beforefocuslost');
    expect(frames()).toHaveLength(1);
    remove();
    expect(frames()).toHaveLength(0);
    send('#layer', 'beforefocuslost');
    expect(frames()).toHaveLength(0);
  });
});

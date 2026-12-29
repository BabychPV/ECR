import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { installKeptFrame } from '../keptFrame';
import { CellsChosenEvent } from '../selection';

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
    <div><button id="tool" aria-controls="menu"></button><p id="bar">Sum: 10</p><input id="field" /><select id="list"></select><div id="grid"><div id="layer"><div class="selection-border-range" style="left: 140px; top: 28px; width: 280px; height: 56px"></div></div></div></div>
    <div id="other"></div><button id="outside"></button><p id="text">Text</p><div id="menu"><button id="item"></button></div>`;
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

  // Ctrl+C with nothing in focus goes to where the person clicked, and a menu of the toolbar belongs to the block (React sends it there).
  it('is seen after a click on plain text of the block and in a menu of its toolbar, not on other text', () => {
    const click = (selector: string): void => {
      (document.activeElement as HTMLElement | null)?.blur();
      document.getSelection()?.collapse(document.querySelector(selector)?.firstChild ?? null, 0);
      document.dispatchEvent(new Event('selectionchange'));
    };
    click('#bar');
    expect(seen(), 'text of the block').toBe(true);
    click('#text');
    expect(seen(), 'text beside the block').toBe(false);
    document.querySelector<HTMLElement>('#item')?.focus();
    expect(seen(), 'menu').toBe(true);
  });

  it.each(['focuscell', 'setrange', CellsChosenEvent])('goes with the next choice in this table (%s)', (name) => {
    send('#layer', name);
    expect(frames()).toHaveLength(0);
  });

  it.each(['focuscell', 'setrange'])('waits while another table is used, and is seen again back in this one: Ctrl+C gives its cells (%s)', (name) => {
    document.querySelector<HTMLElement>('#outside')?.focus();
    send('#other', name);
    expect(seen()).toBe(false);
    document.querySelector<HTMLElement>('#tool')?.focus();
    expect(seen()).toBe(true);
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

  it('leaves no listener and no observer behind after twenty tables', () => {
    remove();
    let held = 0;
    let watched = 0;
    vi.stubGlobal('ResizeObserver', class {
      private on = false;
      observe(): void { if (!this.on) watched += 1; this.on = true; }
      disconnect(): void { if (this.on) watched -= 1; this.on = false; }
    });
    const node = document.querySelector('#grid') as HTMLElement;
    const spies = [document, node].flatMap((target) => {
      const add = target.addEventListener.bind(target);
      const take = target.removeEventListener.bind(target);

      return [
        vi.spyOn(target, 'addEventListener').mockImplementation((type: string, listener: EventListenerOrEventListenerObject | null) => { held += 1; add(type, listener as EventListener); }),
        vi.spyOn(target, 'removeEventListener').mockImplementation((type: string, listener: EventListenerOrEventListenerObject | null) => { held -= 1; take(type, listener as EventListener); }),
      ];
    });

    for (let i = 0; i < 20; i++) {
      const uninstall = installKeptFrame(node);
      send('#layer', 'beforefocuslost');
      expect([held > 0, watched, frames().length]).toEqual([true, 1, 1]);
      uninstall();
      expect([held, watched, frames().length], `table ${String(i + 1)}`).toEqual([0, 0, 0]);
    }
    for (const spy of spies) spy.mockRestore();
  });
});

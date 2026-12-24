import { useRef, type JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render } from '@testing-library/react';
import { installKeyCommitGate } from '../keyCommitGate';
import { QuietMs, useLoadingRowGuard, type LoadingAction, type LoadingPlace } from '../loadingRowGuard';

/**
 * fx-head-preview-raw-codes with paging: nothing acts on a row that is not read yet; what was tried says why; nothing typed too early lands later.
 * The shortcuts that read their rows themselves (paste, undo, redo) and those that touch no cell (save) go on: `DocumentGrid.paging.test.tsx`.
 */
const reached: string[] = [];
const refused = vi.fn();
const Kinds = ['keydown', 'paste', 'copy', 'cut', 'dblclick'];

/** The selected cell and whether its row is here; `copyWaits` - somewhere in the selection there is a row that is not. */
interface Selected { readonly cell: string; readonly loading: boolean; readonly copyWaits?: boolean }
function Stand({ cell: selected, loading, copyWaits = loading }: Selected): JSX.Element {
  const container = useRef<HTMLDivElement | null>(null);
  const placeOf = (action: LoadingAction): LoadingPlace =>
    action === 'copy' ? { place: 'rows', why: copyWaits ? 'copy later' : null } : { place: selected, why: loading ? 'row later' : null };
  useLoadingRowGuard(container, placeOf, refused);

  return (
    <>
      <div ref={container}><div data-testid="cell" tabIndex={0} /><input aria-label="editor" /></div>
      <input aria-label="elsewhere" />
    </>
  );
}
const waiting = <Stand cell="1:1" loading />;
const arrived = <Stand cell="1:1" loading={false} />;
const cell = (): HTMLElement => document.querySelector('[data-testid="cell"]') as HTMLElement;
const field = (name: string): HTMLElement => document.querySelector(`input[aria-label="${name}"]`) as HTMLElement;
const note = (event: Event): void => { reached.push(event instanceof KeyboardEvent ? event.key : event.type); };
const send = (target: Element, kind: string, init: KeyboardEventInit = {}): boolean =>
  target.dispatchEvent(kind === 'keydown' ? new KeyboardEvent(kind, { bubbles: true, cancelable: true, ...init }) : new Event(kind, { bubbles: true, cancelable: true }));

beforeEach(() => {
  vi.useFakeTimers();
  reached.length = 0;
  refused.mockClear();
  for (const kind of Kinds) document.addEventListener(kind, note);
});
afterEach(() => {
  for (const kind of Kinds) document.removeEventListener(kind, note);
  cleanup();
  vi.useRealTimers();
});

describe('the selected row is still loading', () => {
  it.each(['8', 'Enter', 'F2', 'Delete', 'Backspace'])('the key %s is refused with a word', (key) => {
    render(waiting);
    expect(send(cell(), 'keydown', { key })).toBe(false);
    expect(reached).toEqual([]);
    expect(refused.mock.calls).toEqual([['row later']]);
  });

  it('a character typed with AltGr is refused with a word', () => {
    render(waiting);
    expect(send(cell(), 'keydown', { key: '@', ctrlKey: true, altKey: true, modifierAltGraph: true })).toBe(false);
    expect(refused).toHaveBeenCalledTimes(1);
  });

  it.each(['cut', 'dblclick'])('%s is refused with a word', (kind) => {
    render(waiting);
    expect(send(cell(), kind)).toBe(false);
    expect(reached).toEqual([]);
    expect(refused.mock.calls).toEqual([['row later']]);
  });

  it('a copy is refused with its own word, also when only a part of the selection is not here', () => {
    render(<Stand cell="1:1" loading={false} copyWaits />);
    expect(send(cell(), 'keydown', { key: '8' })).toBe(true);
    expect(send(cell(), 'copy')).toBe(false);
    expect(reached).toEqual(['8']);
    expect(refused.mock.calls).toEqual([['copy later']]);
  });

  it('moving, selecting, the shortcuts of the page and what reads its rows itself go on; so does a field, elsewhere or of an open editor', () => {
    render(waiting);
    for (const key of ['ArrowDown', 'Tab', 'PageDown', 'Home', 'Escape']) expect(send(cell(), 'keydown', { key })).toBe(true);
    for (const key of ['f', 'c', 'v', 'z', 'y', 's']) expect(send(cell(), 'keydown', { key, ctrlKey: true })).toBe(true);
    expect(send(cell(), 'paste')).toBe(true);
    expect(send(field('elsewhere'), 'keydown', { key: '8' })).toBe(true);
    expect(send(field('editor'), 'keydown', { key: '8' })).toBe(true);
    expect(refused).not.toHaveBeenCalled();
  });

  it('a series of keys gives one message', () => {
    render(waiting);
    for (const key of ['8', '5', '1']) send(cell(), 'keydown', { key });
    expect(refused).toHaveBeenCalledTimes(1);
  });

  it('a key on the page itself belongs to the table that was touched last', () => {
    render(waiting);
    send(document.body, 'keydown', { key: '8' });
    expect(reached).toEqual(['8']);
    cell().dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    expect(send(document.body, 'keydown', { key: '8' })).toBe(false);
  });
});

describe('the row arrives', () => {
  it('in the middle of «851»: no «51» lands; after a pause typing works', () => {
    const { rerender } = render(waiting);
    send(cell(), 'keydown', { key: '8' });
    vi.advanceTimersByTime(100);
    rerender(arrived);
    expect(send(cell(), 'keydown', { key: '5' })).toBe(false);
    vi.advanceTimersByTime(100);
    expect(send(cell(), 'keydown', { key: '1' })).toBe(false);
    expect(reached).toEqual([]);

    vi.advanceTimersByTime(QuietMs + 1);
    expect(send(cell(), 'keydown', { key: '9' })).toBe(true);
    expect(reached).toEqual(['9']);
  });

  it('a word typed longer than one message stands: the rest is still refused with a word', () => {
    const { rerender } = render(waiting);
    send(cell(), 'keydown', { key: '1' });
    rerender(arrived);
    for (let i = 0; i < 15; i += 1) {
      vi.advanceTimersByTime(300);
      expect(send(cell(), 'keydown', { key: '1' })).toBe(false);
    }
    expect(refused).toHaveBeenCalledTimes(2);
  });

  it('nothing was tried before: the first key works at once', () => {
    const { rerender } = render(waiting);
    rerender(arrived);
    expect(send(cell(), 'keydown', { key: '9' })).toBe(true);
  });

  it('the person went to a cell whose row is here: it takes the first key at once', () => {
    const { rerender } = render(waiting);
    send(cell(), 'keydown', { key: '8' });
    rerender(<Stand cell="0:1" loading={false} />);
    expect(send(cell(), 'keydown', { key: '9' })).toBe(true);
    expect(reached).toEqual(['9']);
  });

  it('the key queue of the grid holds nothing from before', () => {
    const { rerender } = render(waiting);
    const dispose = installKeyCommitGate(cell().parentElement as HTMLElement, () => undefined);
    send(cell(), 'keydown', { key: 'ArrowDown' });
    reached.length = 0;
    send(cell(), 'keydown', { key: '8' }); // the queue would hold it for the step of the arrow
    rerender(arrived);
    vi.advanceTimersByTime(2_000);
    expect(reached).toEqual([]);
    dispose();
  });

  it('a key the queue held for the step of an arrow is judged by the cell it reaches: a grey row refuses it with a word', () => {
    const { rerender } = render(<Stand cell="0:1" loading={false} />);
    const container = cell().parentElement as HTMLElement;
    const dispose = installKeyCommitGate(container, () => undefined);
    send(cell(), 'keydown', { key: 'ArrowDown' });
    expect(send(cell(), 'keydown', { key: '8' }), 'held by the queue').toBe(false);
    expect(refused).not.toHaveBeenCalled();
    rerender(waiting);
    container.dispatchEvent(new CustomEvent('focuscell', { bubbles: true }));
    vi.advanceTimersByTime(2_000);
    expect(refused.mock.calls).toEqual([['row later']]);
    expect(reached).not.toContain('8');
    dispose();
  });
});

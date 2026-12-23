import { useRef, type JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render } from '@testing-library/react';
import { installKeyCommitGate } from '../keyCommitGate';
import { QuietMs, useFirstRowsGuard } from '../firstRowsGuard';

/** fx-head-preview-raw-codes: nothing acts on a part of the table; what was tried says why; nothing typed too early lands later. */
const reached: string[] = [];
const refused = vi.fn();
const Kinds = ['keydown', 'paste', 'copy', 'cut', 'dblclick'];

function Stand({ active }: { readonly active: boolean }): JSX.Element {
  const container = useRef<HTMLDivElement | null>(null);
  useFirstRowsGuard(active, container, refused);

  return (
    <>
      <div ref={container}><div data-testid="cell" tabIndex={0} /></div>
      <input aria-label="elsewhere" />
    </>
  );
}
const cell = (): HTMLElement => document.querySelector('[data-testid="cell"]') as HTMLElement;
const elsewhere = (): HTMLElement => document.querySelector('input') as HTMLElement;
const note = (event: Event): void => { reached.push(event instanceof KeyboardEvent ? event.key : event.type); };
const send = (target: Element, kind: string, init: KeyboardEventInit = {}): boolean =>
  target.dispatchEvent(kind === 'keydown' ? new KeyboardEvent(kind, { bubbles: true, cancelable: true, ...init }) : new Event(kind, { bubbles: true, cancelable: true }));

beforeEach(() => {
  vi.useFakeTimers({ toFake: ['performance', 'setTimeout', 'clearTimeout', 'Date'] });
  reached.length = 0;
  refused.mockClear();
  for (const kind of Kinds) document.addEventListener(kind, note);
});
afterEach(() => {
  for (const kind of Kinds) document.removeEventListener(kind, note);
  cleanup();
  vi.useRealTimers();
});

describe('only the first rows are there', () => {
  it.each(['8', 'Enter', 'F2', 'Delete', 'Backspace'])('the key %s is refused with a word', (key) => {
    render(<Stand active />);
    expect(send(cell(), 'keydown', { key })).toBe(false);
    expect(reached).toEqual([]);
    expect(refused).toHaveBeenCalledTimes(1);
  });

  it.each(['c', 'x', 'v', 'z', 'y', 'd', 's'])('Ctrl+%s is refused with a word', (key) => {
    render(<Stand active />);
    expect(send(cell(), 'keydown', { key, ctrlKey: true })).toBe(false);
    expect(refused).toHaveBeenCalledTimes(1);
  });

  it.each(['paste', 'copy', 'cut', 'dblclick'])('%s is refused with a word', (kind) => {
    render(<Stand active />);
    expect(send(cell(), kind)).toBe(false);
    expect(reached).toEqual([]);
    expect(refused).toHaveBeenCalledTimes(1);
  });

  it('moving, selecting and the shortcuts of the page go on; so does a field elsewhere', () => {
    render(<Stand active />);
    for (const key of ['ArrowDown', 'Tab', 'PageDown', 'Home', 'Escape']) expect(send(cell(), 'keydown', { key })).toBe(true);
    expect(send(cell(), 'keydown', { key: 'f', ctrlKey: true })).toBe(true);
    expect(send(elsewhere(), 'keydown', { key: '8' })).toBe(true);
    expect(refused).not.toHaveBeenCalled();
  });

  it('a series of keys gives one message', () => {
    render(<Stand active />);
    for (const key of ['8', '5', '1']) send(cell(), 'keydown', { key });
    expect(refused).toHaveBeenCalledTimes(1);
  });

  it('a key on the page itself belongs to the table that was touched last', () => {
    render(<Stand active />);
    send(document.body, 'keydown', { key: '8' });
    expect(reached).toEqual(['8']);
    cell().dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    expect(send(document.body, 'keydown', { key: '8' })).toBe(false);
  });
});

describe('the whole table arrives', () => {
  it('in the middle of «851»: no «51» lands; after a pause typing works', () => {
    const { rerender } = render(<Stand active />);
    send(cell(), 'keydown', { key: '8' });
    vi.advanceTimersByTime(100);
    rerender(<Stand active={false} />);
    expect(send(cell(), 'keydown', { key: '5' })).toBe(false);
    vi.advanceTimersByTime(100);
    expect(send(cell(), 'keydown', { key: '1' })).toBe(false);
    expect(reached).toEqual([]);

    vi.advanceTimersByTime(QuietMs + 1);
    expect(send(cell(), 'keydown', { key: '9' })).toBe(true);
    expect(reached).toEqual(['9']);
  });

  it('nothing was tried before: the first key works at once', () => {
    const { rerender } = render(<Stand active />);
    rerender(<Stand active={false} />);
    expect(send(cell(), 'keydown', { key: '9' })).toBe(true);
  });

  it('the key queue of the grid holds nothing from before', () => {
    const { rerender } = render(<Stand active />);
    const dispose = installKeyCommitGate(cell().parentElement as HTMLElement);
    send(cell(), 'keydown', { key: 'ArrowDown' });
    reached.length = 0;
    send(cell(), 'keydown', { key: '8' }); // the queue would hold it for the step of the arrow
    rerender(<Stand active={false} />);
    vi.advanceTimersByTime(2_000);
    expect(reached).toEqual([]);
    dispose();
  });
});

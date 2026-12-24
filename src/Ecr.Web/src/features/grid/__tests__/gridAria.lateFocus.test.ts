import { afterEach, describe, expect, it } from 'vitest';
import type { PluginProviders } from '@revolist/revogrid';
import { GridAriaPlugin } from '../gridAria';

/**
 * fx-grid-late-focus (e2e run 51599626330, `tableQueryFilterSort.spec.ts` light): the grid gives the browser's focus to a cell only when it has DRAWN
 * the cursor, a frame or more after the click. Ctrl+Shift+L pressed in between moved the focus to «+ Filter», and the drawing took it back: the next
 * keys went into a cell. The library does not export the plugin that calls `focus()` (`plugins/wcag`), so its listener is written here as it is there.
 */
interface Stand { readonly grid: HTMLElement; readonly cell: (row: number) => HTMLElement; readonly outside: HTMLButtonElement; readonly other: HTMLButtonElement }
let cleanUp: () => void = () => undefined;

function stand(): Stand {
  const grid = document.createElement('div');
  grid.innerHTML =
    '<revogr-overlay-selection></revogr-overlay-selection><revogr-data type="rgRow" col-type="rgCol">' +
    [0, 1].map((row) => `<div tabindex="-1" data-rgrow="${String(row)}" data-rgcol="1"></div>`).join('') +
    '</revogr-data>';
  const outside = document.createElement('button');
  const other = document.createElement('button');
  document.body.append(outside, other, grid);
  const element = grid as unknown as HTMLRevoGridElement;
  grid.addEventListener('afterfocus', (event) => {
    if (event.defaultPrevented) return;
    const at = (event as CustomEvent<{ rowIndex: number; colIndex: number }>).detail;
    grid.querySelector<HTMLElement>(`[data-rgrow="${String(at.rowIndex)}"][data-rgcol="${String(at.colIndex)}"]`)?.focus();
  });
  const plugin = new GridAriaPlugin(element, {} as PluginProviders);
  cleanUp = () => {
    plugin.destroy();
    [grid, outside, other].forEach((node) => node.remove());
  };

  return { grid, outside, other, cell: (row) => grid.querySelector(`[data-rgrow="${String(row)}"]`) as HTMLElement };
}

const fire = (at: Element, name: string, detail: unknown): boolean => at.dispatchEvent(new CustomEvent(name, { detail, bubbles: true, cancelable: true }));
/** A person's step to the cell: the order (`applyfocus`), and later the drawing (`afterfocus`), as `revogr-focus` reports it. */
const step = ({ grid }: Stand, row: number): void => {
  fire(grid.querySelector('revogr-overlay-selection') as Element, 'applyfocus', { range: { x: 1, y: row, x1: 1, y1: row }, rowType: 'rgRow', colType: 'rgCol' });
};
const drawn = ({ grid }: Stand, row: number): void => {
  fire(grid.querySelector('revogr-overlay-selection') as Element, 'afterfocus', { rowType: 'rgRow', colType: 'rgCol', rowIndex: row, colIndex: 1 });
};
const click = (at: Stand, row: number): void => {
  at.cell(row).dispatchEvent(new MouseEvent('mousedown', { bubbles: true, cancelable: true }));
  step(at, row);
};

afterEach(() => cleanUp());

describe('the focus after a step of the grid that is drawn late', () => {
  it('a person who has left the grid since keeps the focus', () => {
    const at = stand();
    click(at, 0);
    at.outside.focus();
    drawn(at, 0);

    expect(document.activeElement).toBe(at.outside);
  });

  it('the same after an arrow or Enter: the step itself comes after the person has left', () => {
    const at = stand();
    at.cell(0).focus();
    at.outside.focus();
    step(at, 1);
    drawn(at, 1);

    expect(document.activeElement).toBe(at.outside);
  });

  it.each([
    ['nothing else was focused', () => undefined],
    ['the focus stood outside before the click', (at: Stand) => at.outside.focus()],
  ])('a click on a cell gives it the focus: %s', (_name, before) => {
    const at = stand();
    before(at);
    click(at, 0);
    drawn(at, 0);

    expect(document.activeElement).toBe(at.cell(0));
  });

  it('the focus stood on the same control before the click, and the person has gone back to it', () => {
    const at = stand();
    at.outside.focus();
    click(at, 0);
    at.outside.focus();
    drawn(at, 0);

    expect(document.activeElement).toBe(at.outside);
  });

  it('a jump from outside («Go to» of Issues) still brings the focus into the grid, also after a step that was never drawn', () => {
    const at = stand();
    click(at, 0);
    at.outside.focus();
    drawn(at, 1);

    expect(document.activeElement).toBe(at.cell(1));

    at.outside.focus();
    drawn(at, 0);
    expect(document.activeElement).toBe(at.cell(0));
  });

  it('one step answers for one drawing: the next jump to the same cell is not refused', () => {
    const at = stand();
    click(at, 0);
    at.outside.focus();
    drawn(at, 0);
    drawn(at, 0);

    expect(document.activeElement).toBe(at.cell(0));
  });

  it('the place before an earlier click is not remembered for a later step', () => {
    const at = stand();
    at.outside.focus();
    click(at, 0);
    drawn(at, 0);
    at.outside.focus();
    step(at, 1);
    drawn(at, 1);

    expect(document.activeElement).toBe(at.outside);
  });
});

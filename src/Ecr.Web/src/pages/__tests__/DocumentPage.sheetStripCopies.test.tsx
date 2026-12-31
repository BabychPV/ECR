import type { JSX } from 'react';
import { afterEach, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { gridComes, mockFetch, renderPage, SlowEnvTimeout } from './sheetStripKit';

/**
 * F397: the tabs of the sheets stand under the page until the grid has loaded, and in the panel of the grid after that. They are the same
 * elements all the time: a tab that is pressed at that moment is not lost, in a document with copies of a sheet either.
 */

vi.mock('@/features/grid/SheetWorkspace', async () => (await import('./sheetStripKit')).lateGrid());

vi.mock('@/features/methodologies/CalculationResultsPanel', () => ({
  CalculationResultsPanel: (): JSX.Element => <div />,
}));

vi.mock('@/features/import/ImportPanel', () => ({
  ImportPanel: (): JSX.Element => <button type="button">import-stub</button>,
}));

afterEach(() => {
  vi.unstubAllGlobals();
});

it(
  'a press on the tab of a copy while the grid appears opens that copy',
  async () => {
    mockFetch([
      { code: 'UNIT', ordinal: 0, copyOrdinal: 1 },
      { code: 'UNIT', ordinal: 0, copyOrdinal: 2, copyId: 71 },
      { code: 'UNIT', ordinal: 0, copyOrdinal: 3, copyId: 72 },
      { code: 'AIR', ordinal: 1 },
    ]);
    renderPage();

    const strip = await screen.findByRole('tablist', undefined, { timeout: SlowEnvTimeout });
    const first = screen.getByRole('tab', { name: /Sheet UNIT 1/ });
    const second = screen.getByRole('tab', { name: /Sheet UNIT 3/ });
    expect(screen.queryByTestId('grid-panel')).toBeNull();

    // The button goes down before the grid is there, and up after it.
    second.focus();
    fireEvent.pointerDown(second);
    fireEvent.mouseDown(second);
    const panel = await gridComes();

    expect(screen.getByRole('tablist')).toBe(strip);
    expect(screen.getByRole('tab', { name: /Sheet UNIT 1/ })).toBe(first);
    expect(screen.getByRole('tab', { name: /Sheet UNIT 3/ })).toBe(second);
    // A browser gives no click to an element that moved under a press: the tabs go into the panel after it.
    expect(panel.contains(strip)).toBe(false);
    expect(strip.closest('.doc-sheet-bar')?.contains(screen.getByTestId('grid-scroll'))).toBe(true);
    expect(document.activeElement).toBe(second);

    fireEvent.pointerUp(second);
    fireEvent.mouseUp(second);
    fireEvent.click(second);
    expect(second.getAttribute('aria-selected')).toBe('true');
    expect(screen.getByTestId('grid-panel').getAttribute('data-table')).toBe('T3');
    await waitFor(() => {
      expect(screen.getByTestId('grid-panel').contains(strip)).toBe(true);
    });
    expect(screen.getByRole('tablist')).toBe(strip);
    expect(screen.getByRole('tab', { name: /Sheet UNIT 3/ })).toBe(second);
    expect(document.activeElement).toBe(second);
  },
  SlowEnvTimeout,
);

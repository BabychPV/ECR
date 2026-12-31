import type { JSX } from 'react';
import { afterEach, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { gridComes, mockFetch, renderPage, SlowEnvTimeout } from './sheetStripKit';

/**
 * F397: the tabs of the sheets stand under the page until the grid has loaded, and in the panel of the grid after that. They are the same
 * elements all the time: a tab that is pressed at that moment is not lost.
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
  'the tabs stay the same elements when the grid appears; a press in between opens the sheet',
  async () => {
    mockFetch([
      { code: 'GEN', ordinal: 0 },
      { code: 'AIR', ordinal: 1 },
    ]);
    renderPage();

    const strip = await screen.findByRole('tablist', undefined, { timeout: SlowEnvTimeout });
    const first = screen.getByRole('tab', { name: /Sheet GEN/ });
    const second = screen.getByRole('tab', { name: /Sheet AIR/ });
    expect(screen.queryByTestId('grid-panel')).toBeNull();

    // The button goes down before the grid is there, and up after it.
    second.focus();
    fireEvent.pointerDown(second);
    fireEvent.mouseDown(second);
    const panel = await gridComes();

    expect(screen.getByRole('tablist')).toBe(strip);
    expect(screen.getByRole('tab', { name: /Sheet GEN/ })).toBe(first);
    expect(screen.getByRole('tab', { name: /Sheet AIR/ })).toBe(second);
    // A browser gives no click to an element that moved under a press: the tabs go into the panel after it.
    expect(panel.contains(strip)).toBe(false);
    expect(strip.closest('.doc-sheet-bar')?.contains(screen.getByTestId('grid-scroll'))).toBe(true);
    expect(document.activeElement).toBe(second);

    // The grid has pushed the strip away from under the pointer: the release falls on the grid, and the browser gives no click.
    fireEvent.pointerUp(panel);
    fireEvent.mouseUp(panel);
    await waitFor(() => {
      expect(second.getAttribute('aria-selected')).toBe('true');
    });
    expect(screen.getByTestId('grid-panel').getAttribute('data-table')).toBe('T2');
    await waitFor(() => {
      expect(screen.getByTestId('grid-panel').contains(strip)).toBe(true);
    });
    expect(screen.getByRole('tablist')).toBe(strip);
    expect(screen.getByRole('tab', { name: /Sheet AIR/ })).toBe(second);
    expect(document.activeElement).toBe(second);
  },
  SlowEnvTimeout,
);

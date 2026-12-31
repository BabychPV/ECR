import type { JSX } from 'react';
import { afterEach, expect, it, vi } from 'vitest';
import { fireEvent, screen } from '@testing-library/react';
import { gridComes, mockFetch, renderPage, SlowEnvTimeout } from './sheetStripKit';

/** F397: whoever walks the tabs of the sheets with the keyboard keeps the focus when the grid appears and the tabs go into its panel. */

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
  'a tab in focus keeps it without a press, and the keys go on from it',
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
    first.focus();

    const panel = await gridComes();

    // Nothing holds the tabs back here: they have moved.
    expect(panel.contains(strip)).toBe(true);
    expect(screen.getByRole('tab', { name: /Sheet UNIT 1/ })).toBe(first);
    expect(document.activeElement).toBe(first);

    fireEvent.keyDown(first, { key: 'ArrowRight', code: 'ArrowRight' });
    expect(document.activeElement).toBe(screen.getByRole('tab', { name: /Sheet UNIT 2/ }));
  },
  SlowEnvTimeout,
);

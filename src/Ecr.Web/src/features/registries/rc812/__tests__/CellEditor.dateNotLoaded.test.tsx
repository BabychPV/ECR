import { MantineProvider } from '@mantine/core';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { CellEditor } from '../CellEditor';
import type { RegistryField } from '../rowModel';

vi.mock('@/shared/dates/DateInputWithStyles', () => {
  throw new TypeError('Failed to fetch dynamically imported module');
});

beforeEach(() => void vi.spyOn(console, 'error').mockImplementation(() => undefined));
afterEach(() => vi.restoreAllMocks());

it('the date field was not loaded: the focus stays in the cell, and Esc leaves it with nothing written', async () => {
  const onCancel = vi.fn();
  const onCommit = vi.fn();
  render(
    <MantineProvider>
      <CellEditor
        field={{ dataType: 'Date' } as RegistryField}
        label="Commissioned, row 1"
        value="2026-01-05"
        display="05.01.2026"
        lookupCode={null}
        asOf={null}
        onCommit={onCommit}
        onCancel={onCancel}
      />
    </MantineProvider>,
  );
  const again = await screen.findByRole('button', { name: /common\.partNotLoadedShort/ });
  await waitFor(() => expect(document.activeElement).toBe(again));
  fireEvent.keyDown(again, { key: 'Escape' });
  expect(onCancel).toHaveBeenCalledTimes(1);
  expect(onCommit).not.toHaveBeenCalled();
});

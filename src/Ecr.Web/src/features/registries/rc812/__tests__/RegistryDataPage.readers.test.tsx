import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import { loadCatalog } from '@/shared/i18n';
import { mockServer, showDataPage, type SentBatch, type ServerOptions } from './fixtures';

/**
 * F158: a formula that knows a record by its name or key finds nothing after a change, or takes another number without a word. Whoever
 * changes the value is told which formulas and scripts read it, before the save.
 */
vi.mock('@/features/registries/systemRegistryCodes', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/registries/systemRegistryCodes')>()),
  useSystemRegistryCodes: () => ({
    data: new Map([['gas.stream', 'STREAM'], ['gas.case', 'STREAM_CASE'], ['gas.composition', 'GAS_COMPOSITION']]),
    isSuccess: true,
    isPending: false,
    error: null,
    refetch: () => undefined,
  }),
}));

const committed = (sent: readonly SentBatch[]): SentBatch[] => sent.filter((b) => !b.dryRun);

const read: NonNullable<ServerOptions['readers']> = {
  total: 1,
  mayRead: 0,
  namesShown: true,
  items: [{ kind: 'templateFormula', id: '5', label: 'TPL v1: SHEET.TABLE', route: null, name: null }],
};

async function changeCaseName(): Promise<void> {
  const cell = document.querySelector<HTMLElement>('[data-cell="0:1"]')!;
  act(() => cell.focus());
  fireEvent.keyDown(cell, { key: 'Enter' });
  const input = await within(cell).findByRole('textbox');
  fireEvent.change(input, { target: { value: 'Renamed' } });
  fireEvent.keyDown(input, { key: 'Enter' });
}

beforeEach(async () => {
  mockServer();
  await loadCatalog('en', 'private');
  await loadCatalog('en', 'public');
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('Registry data: who reads a changed value', () => {
  it('names the readers and saves only after the answer', async () => {
    const sent = mockServer({ readers: read });
    showDataPage();
    await screen.findByRole('grid');

    await changeCaseName();
    fireEvent.keyDown(window, { key: 's', ctrlKey: true });

    expect(await screen.findByText('TPL v1: SHEET.TABLE')).toBeDefined();
    expect(committed(sent)).toHaveLength(0);

    fireEvent.click(await screen.findByRole('button', { name: 'Save anyway' }));
    await waitFor(() => expect(committed(sent)).toHaveLength(1));
    expect(committed(sent)[0]?.items[0]?.values).toEqual({ CASE_NAME: 'Renamed' });
  });

  it('asks nothing when nobody reads the value', async () => {
    const sent = mockServer();
    showDataPage();
    await screen.findByRole('grid');

    await changeCaseName();
    fireEvent.keyDown(window, { key: 's', ctrlKey: true });

    await waitFor(() => expect(committed(sent)).toHaveLength(1));
    expect(screen.queryByRole('button', { name: 'Save anyway' })).toBeNull();
  });
});

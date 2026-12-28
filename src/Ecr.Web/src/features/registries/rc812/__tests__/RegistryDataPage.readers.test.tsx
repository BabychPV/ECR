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

async function changeCaseName(text = 'Renamed', at = '0:1'): Promise<void> {
  const cell = document.querySelector<HTMLElement>(`[data-cell="${at}"]`)!;
  act(() => cell.focus());
  fireEvent.keyDown(cell, { key: 'Enter' });
  const input = await within(cell).findByRole('textbox');
  fireEvent.change(input, { target: { value: text } });
  fireEvent.keyDown(input, { key: 'Enter' });
  // Enter moves the focus to the row below in the next frame. A frame that comes later takes the focus from whatever is opened next: a cell being
  // edited closes with its old value, and the change is lost.
  const [row, column] = at.split(':');
  const below = document.querySelector(`[data-cell="${String(Number(row) + 1)}:${String(column)}"]`);
  await waitFor(() => expect(document.activeElement).toBe(below));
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

  it('sends nothing when the change is undone while the question is open', async () => {
    const sent = mockServer({ readers: read });
    showDataPage();
    await screen.findByRole('grid');
    const before = document.querySelector('[data-cell="0:1"]')?.textContent ?? '';

    await changeCaseName();
    fireEvent.keyDown(window, { key: 's', ctrlKey: true });
    const saveAnyway = await screen.findByRole('button', { name: 'Save anyway' });
    await changeCaseName(before);
    fireEvent.click(saveAnyway);

    await waitFor(() => expect(document.querySelector('[data-value-readers]')).toBeNull());
    expect(committed(sent)).toHaveLength(0);
  });

  it('sends nothing when another value became invalid while the question is open', async () => {
    const sent = mockServer({ readers: read });
    showDataPage();
    await screen.findByRole('grid');

    await changeCaseName();
    fireEvent.keyDown(window, { key: 's', ctrlKey: true });
    const saveAnyway = await screen.findByRole('button', { name: 'Save anyway' });
    await changeCaseName('not a number', '0:2');
    expect(document.querySelector('[data-cell="0:2"]')?.textContent).toContain('not a number');
    fireEvent.click(saveAnyway);

    await waitFor(() => expect(document.querySelector('[data-value-readers]')).toBeNull());
    expect(committed(sent)).toHaveLength(0);
  });

  it('brings the question to the person and gives the focus back', async () => {
    mockServer({ readers: read });
    const scrolled = vi.spyOn(HTMLElement.prototype, 'scrollIntoView');
    showDataPage();
    await screen.findByRole('grid');

    await changeCaseName();
    fireEvent.keyDown(window, { key: 's', ctrlKey: true });

    const keepEditing = await screen.findByRole('button', { name: 'Keep editing' });
    await waitFor(() => expect(document.activeElement).toBe(keepEditing));
    expect(scrolled.mock.contexts).toContain(document.querySelector('[data-value-readers]'));

    fireEvent.click(keepEditing);
    await waitFor(() => expect(document.activeElement).toBe(document.querySelector('[data-cell="1:1"]')));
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

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '@/features/grid/autosave';
import { resetPending } from '@/features/grid/pendingStore';
import { DocumentGrid } from '@/features/grid/DocumentGrid';

/**
 * Ctrl+Shift+L while the table is still on its way: «+ Filter» comes with the rows, the key was listened to by the button itself, so it was lost
 * without a word. The key is kept and carried out when the button comes, unless the person has gone on to something else.
 */
vi.mock('@revolist/react-datagrid', () => ({ RevoGrid: () => <div data-testid="revogrid-stub" /> }));

const slice = {
  cellConfirmations: {}, cellPermissions: {}, periodKey: 202610, tableInstanceId: 1, formulaOverride: null,
  columns: [{
    code: 'A', dataType: 'Decimal', defaultValue: null, displayFormat: null, header: 'H-A', id: 1, isReadOnly: false, isRequired: false,
    isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: 1, unitId: null, unitSymbol: null,
  }],
  rows: [{ cells: { A: '5' }, isOrphaned: false, label: null, ordinal: 0, rowKey: 'r1', rowKind: 'Item', rowVersion: 'v1' }],
} as unknown as TableSliceDto;

let arrive: () => void;
const add = (): HTMLElement | null => document.querySelector('[data-tq-add]');
const shortcut = (): boolean => fireEvent.keyDown(document.activeElement ?? document.body, { key: 'L', ctrlKey: true, shiftKey: true });
const arrived = async (): Promise<void> => {
  act(() => arrive());
  await waitFor(() => expect(add()).not.toBeNull());
  await act(async () => { await Promise.resolve(); });
};

beforeEach(() => {
  const ready = new Promise<void>((resolve) => { arrive = resolve; });
  vi.stubGlobal('fetch', vi.fn(async () => {
    await ready;

    return new Response(JSON.stringify(slice), { status: 200, headers: { 'Content-Type': 'application/json' } });
  }));
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <button type="button">elsewhere</button>
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={77} periodKey={202610} readOnly={false} allowsDynamicRows maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
});

afterEach(() => {
  cleanup();
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('Ctrl+Shift+L before «+ Filter» is there', () => {
  it('is carried out when the button comes, and the browser does not get the key', async () => {
    expect(add()).toBeNull();
    expect(shortcut()).toBe(false);
    await arrived();

    await waitFor(() => expect(document.activeElement).toBe(add()));
  });

  it('nothing pressed: the button takes no focus', async () => {
    await arrived();

    expect(document.activeElement).toBe(document.body);
  });

  it.each([
    ['another field has the focus', () => screen.getByText('elsewhere').focus()],
    ['another key was pressed', () => fireEvent.keyDown(document.body, { key: 'a' })],
    ['something was clicked', () => fireEvent.mouseDown(document.body)],
  ])('the person has gone on: %s', async (_name, goOn) => {
    shortcut();
    act(() => { goOn(); });
    const before = document.activeElement;
    await arrived();

    expect(document.activeElement).toBe(before);
  });
});

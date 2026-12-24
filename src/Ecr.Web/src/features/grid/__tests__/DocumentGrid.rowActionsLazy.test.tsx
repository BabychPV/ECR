import { afterEach, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { publishFocus, resetFocus } from '../focusStore';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * "Delete row" and "Lock rows…" are a lazy chunk (bundle budget). Until it is there the same buttons stand in their place, disabled:
 * the toolbar does not move. ⛔ A locked row is read-only by the slice's `cellPermissions`, with or without the chunk.
 *
 * Mutation: an empty Suspense fallback → no buttons before the chunk, red.
 */
const chunk = vi.hoisted(() => {
  const gate: { open: () => void; ready: Promise<void> } = { open: () => undefined, ready: Promise.resolve() };
  gate.ready = new Promise<void>((resolve) => {
    gate.open = resolve;
  });
  return gate;
});
vi.mock('@/features/grid/GridRowActions', async (importOriginal) => {
  const original = await importOriginal<typeof import('../GridRowActions')>();
  await chunk.ready;
  return original;
});

interface GridProps {
  columns?: { prop?: string; readonly?: (props: { model: unknown }) => boolean }[];
}
let props: GridProps = {};
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (next: GridProps) => {
    props = next;
    return <div data-testid="revogrid-stub" />;
  },
}));

afterEach(() => {
  chunk.open();
  cleanup();
  cancelAutosave();
  resetPending();
  resetFocus();
  vi.unstubAllGlobals();
});

const slice = {
  tableInstanceId: 1,
  periodKey: 202609,
  columns: [{ id: 1, code: 'V', header: 'Value', dataType: 'Decimal', defaultValue: null, displayFormat: null, isReadOnly: false, isRequired: false, isRequiredByMethodology: false, lookupRegistryDefId: null, ordinal: 1, unitId: null, unitSymbol: null }],
  rows: ['r1', 'r2'].map((rowKey, ordinal) => ({ rowKey, ordinal, rowKind: 'Dynamic', label: null, rowVersion: 'AA==', cells: { V: '1' }, isOrphaned: false })),
  cellPermissions: { 'r2:V': 'RowLocked' },
  cellConfirmations: {},
} as unknown as TableSliceDto;

const names = ['grid.deleteRow', 'rowLock.lockAction'];
const buttons = (): (HTMLButtonElement | undefined)[] =>
  names.map((name) => screen.getAllByRole<HTMLButtonElement>('button').find((button) => button.textContent?.includes(name) === true));

it('the buttons keep their place while the chunk loads, then work; a locked row does not wait for it', async () => {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) =>
      Promise.resolve(new Response(JSON.stringify(String(input).includes('/tables/1') ? slice : []), { status: 200, headers: { 'Content-Type': 'application/json' } })),
    ),
  );
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(queryKeys.document.summary(3, 202609), { canLockRows: true });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid documentId={3} tableInstanceId={1} tableDefId={1} sheetCode="S1" tableCode="T1" periodKey={202609} readOnly={false} allowsDynamicRows maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await screen.findByTestId('revogrid-stub');
  // Not in `act`: with a chunk still on its way a synchronous `act` spins on the deferred render (it never lets the import resolve).
  // The browser's scheduler yields - as here.
  const env = globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean };
  env.IS_REACT_ACT_ENVIRONMENT = false;
  publishFocus(1, 202609, { rowIndex: 0, columnIndex: 0 });
  await waitFor(() => expect(document.querySelector('[data-formula-bar="cell"]')).not.toBeNull());
  env.IS_REACT_ACT_ENVIRONMENT = true;

  expect(buttons().map((button) => button?.disabled)).toEqual([true, true]);
  const order = screen.getAllByRole('button').map((button) => button.textContent);
  const readonly = props.columns?.find((column) => column.prop === 'V')?.readonly;
  expect(readonly?.({ model: { __rowKey: 'r1' } })).toBe(false);
  expect(readonly?.({ model: { __rowKey: 'r2' } })).toBe(true);

  chunk.open();
  await waitFor(() => expect(buttons().map((button) => button?.disabled)).toEqual([false, false]), { timeout: 5_000 });
  // The same buttons in the same order (other lazy buttons of the toolbar may have come meanwhile).
  expect(screen.getAllByRole('button').map((button) => button.textContent).filter((text) => order.includes(text))).toEqual(order);
});

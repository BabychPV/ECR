import { afterEach, expect, it, vi } from 'vitest';
import { act, cleanup, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { historyOf, seaWaterRow } from '@/features/permits/history/__tests__/historyFixture';
import { cellSplitRequest, closeCellSplit } from '@/features/permits/history/splitRequest';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * The permit marks are a lazy chunk (bundle budget). ⛔ What a cell ALLOWS never waits for it: a locked cell is read-only by the slice's
 * own `cellPermissions`, and a month shared by two permits opens its split, not the editor, as soon as the history is there.
 *
 * Mutations: decide the split by the loaded marks only → the edit of the shared month is not taken, red; take the lock from the marks
 * → the closed cell is editable, red.
 */
const chunk = vi.hoisted(() => {
  const gate: { open: () => void; ready: Promise<void> } = { open: () => undefined, ready: Promise.resolve() };
  gate.ready = new Promise<void>((resolve) => {
    gate.open = resolve;
  });
  return gate;
});
vi.mock('@/features/permits/history/gridPermitMarks', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/features/permits/history/gridPermitMarks')>();
  await chunk.ready;
  return original;
});

interface StubColumn {
  prop?: string;
  size?: number;
  children?: StubColumn[];
  readonly?: (props: { model: unknown }) => boolean;
  cellTemplate?: (h: unknown, props: { model: unknown; value: unknown }, extra?: unknown) => unknown;
}
interface GridProps {
  columns?: StubColumn[];
  rowSize?: number;
  source?: { __rowKey?: string }[];
  onBeforeeditstart?: (event: CustomEvent<unknown>) => void;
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
  closeCellSplit();
  vi.unstubAllGlobals();
});

const column = (code: string, id: number, dataType: string, lookupRegistryDefId: number | null = null) => ({
  id, code, header: code, dataType, defaultValue: null, displayFormat: null, isReadOnly: false, isRequired: false,
  isRequiredByMethodology: false, lookupRegistryDefId, ordinal: id, unitId: null, unitSymbol: null,
});
const slice = {
  tableInstanceId: 41,
  periodKey: 202602,
  columns: [column('Permit', 1, 'Lookup', 9), column('Feb', 2, 'Decimal'), column('Mar', 3, 'Decimal')],
  rows: [{ rowKey: 'R1', cells: { Feb: '12.4', Mar: '3' }, isOrphaned: false, label: 'Sea Water Intake', ordinal: 0, rowKind: 'Item', rowVersion: 'v1' }],
  cellPermissions: { 'R1:Mar': 'PeriodClosed' },
  cellConfirmations: {},
} as unknown as TableSliceDto;

const model = { __rowKey: 'R1' };
const flat = (columns: readonly StubColumn[]): StubColumn[] => columns.flatMap((item) => (item.children === undefined ? [item] : flat(item.children)));
const columnOf = (code: string): StubColumn | undefined => flat(props.columns ?? []).find((item) => item.prop === code);
const drawn = (code: string): string =>
  JSON.stringify(columnOf(code)?.cellTemplate?.((tag: string, attrs: unknown, children: unknown) => ({ tag, attrs, children }), { model, value: '12.4' }) ?? null);
/** `true` - the grid took the edit away from the editor. */
function startsEdit(code: string): boolean {
  const event = new CustomEvent('beforeeditstart', { detail: { prop: code, model }, cancelable: true });
  act(() => props.onBeforeeditstart?.(event));
  return event.defaultPrevented;
}

it('before the marks chunk: a locked cell is read-only and a shared month opens its split; the marks then come without a layout change', async () => {
  const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('/permit-history')) return Promise.resolve(json(historyOf(seaWaterRow())));
      if (/\/registries(\?|$|\/targets)/.test(url)) return Promise.resolve(json([{ id: 9, code: 'WP', kind: 'PermitHeader', nameL10n: { values: { en: 'Water permits' } } }]));
      return Promise.resolve(json(url.includes('/tables/41') ? slice : []));
    }),
  );
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid documentId={3} tableInstanceId={41} tableDefId={701} periodKey={202602} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await screen.findByTestId('revogrid-stub');
  await waitFor(() => expect(client.getQueryData(['document', 3, 'permit-history', 202602])).toBeDefined());
  await act(() => new Promise((resolve) => setTimeout(resolve, 50)));

  expect(drawn('Feb')).not.toContain('data-split-cell');
  expect(columnOf('Mar')?.readonly?.({ model })).toBe(true);
  expect(columnOf('Feb')?.readonly?.({ model })).toBe(false);
  expect(startsEdit('Feb')).toBe(true);
  expect(cellSplitRequest()).toMatchObject({ tableInstanceId: 41, rowKey: 'R1', columnCode: 'Feb' });
  const before = { rowSize: props.rowSize, sizes: flat(props.columns ?? []).map((item) => item.size) };

  chunk.open();
  await waitFor(() => expect(drawn('Feb')).toContain('data-split-cell'), { timeout: 5_000 });

  // Drawn inside the same cells: neither the row height nor a column width moved, and what is locked stayed locked.
  expect({ rowSize: props.rowSize, sizes: flat(props.columns ?? []).map((item) => item.size) }).toEqual(before);
  expect(columnOf('Mar')?.readonly?.({ model })).toBe(true);
  expect(startsEdit('Feb')).toBe(true);
});

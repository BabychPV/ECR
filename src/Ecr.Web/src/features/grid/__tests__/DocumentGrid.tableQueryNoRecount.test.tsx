import { afterEach, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '@/features/grid/autosave';
import { resetPending } from '@/features/grid/pendingStore';
import { DocumentGrid } from '@/features/grid/DocumentGrid';
import * as attention from '@/features/grid/rowAttention';

/**
 * fx-table-filter-freeze-counts: the row states for Issues are about the whole table, so a filter must not start them again. It did: the
 * names of closed registry entries were collected from the FILTERED rows, and every filter gave a new list.
 */
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { source?: readonly { __rowKey?: string }[] }) => <div data-testid="revogrid-stub" data-order={(props.source ?? []).map((r) => r.__rowKey).join(',')} />,
}));

const column = (code: string, dataType: string, id: number, registry: number | null): Record<string, unknown> => ({
  code, dataType, defaultValue: null, displayFormat: null, header: `H-${code}`, id, isReadOnly: false, isRequired: false,
  isRequiredByMethodology: false, lookupRegistryDefId: registry, ordinal: id, unitId: null, unitSymbol: null,
});
const slice = {
  cellConfirmations: {}, cellPermissions: {}, periodKey: 202610, tableInstanceId: 1, formulaOverride: null,
  columns: [column('A', 'Decimal', 1, null), column('L', 'Lookup', 2, 5)],
  // 71-74 are not in the registry list: their names are asked for separately.
  rows: ['71', '72', '73', '74'].map((entry, i) => ({ cells: { A: String(i), L: entry }, isOrphaned: false, label: null, ordinal: i, rowKey: `r${String(i)}`, rowKind: 'Item', rowVersion: 'v1' })),
} as unknown as TableSliceDto;

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  window.sessionStorage.clear();
});

it('a filter, a second filter and clearing them do not work out the row states of the table again', async () => {
  const states = vi.spyOn(attention, 'tableAttentionOf');
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input);
    const body = url.includes('/registries/') && url.includes('/entries')
      ? []
      : /\/registries(\?|$)/.test(url) ? [{ id: 5, code: 'REG', isTemporal: false, nameL10n: { values: {} }, fields: [] }] : url.includes('/tables/1') ? slice : [];

    return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
  }));
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={77} periodKey={202610} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  const order = (): string => screen.getByTestId('revogrid-stub').getAttribute('data-order') ?? '';
  await waitFor(() => expect(order()).toBe('r0,r1,r2,r3'));
  const click = async (selector: string): Promise<void> => {
    const element = await waitFor(() => { const el = document.querySelector<HTMLElement>(selector); expect(el).not.toBeNull(); return el!; });
    await act(async () => element.click());
  };
  // The names of the entries arrive when they arrive: on a busy machine later than any fixed time. Their recount is over when none came for a second.
  let before = -1;
  while (before !== states.mock.calls.length) {
    before = states.mock.calls.length;
    await act(() => new Promise((resolve) => setTimeout(resolve, 1000)));
  }

  expect(before).toBeGreaterThan(0);

  await click('[data-tq-add]');
  await click('[data-tq-column="L"]');
  await click('[data-tq-editor] input[type="checkbox"]');
  await click('[data-tq-apply]');
  await waitFor(() => expect(order().split(',')).toHaveLength(1));
  await click('[data-tq-clear]');
  await waitFor(() => expect(order()).toBe('r0,r1,r2,r3'));

  expect(states.mock.calls.length).toBe(before);
});

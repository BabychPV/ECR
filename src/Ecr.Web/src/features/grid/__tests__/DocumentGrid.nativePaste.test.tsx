import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * P2 (2026-10-01): paste `12<TAB>8` into C3 when the neighbouring C4 is read-only. Our
 * `onPaste` rejected the batch ("Nothing from this paste was saved"), while RevoGrid's native
 * paste (a `paste` listener on `document`, it does not check `defaultPrevented`)
 * in parallel saved C3 via `afteredit` → `applyRangeEdit`.
 *
 * ⛔ The native paste is suppressed by `beforepasteapply`. NOT `beforepaste`: the react-datagrid
 * wrapper does not subscribe to an event whose name matches the DOM event
 * `onbeforepaste` (`isCoveredByReact`), so `onBeforepaste` silently does nothing
 * (reproduced in the browser). The test holds exactly the prop name.
 */
const props: { current: Record<string, unknown> } = { current: {} };

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (p: Record<string, unknown>) => {
    props.current = p;

    return <div data-testid="revogrid-stub" />;
  },
}));

function column(code: string, ordinal: number): ColumnDto {
  return {
    code,
    dataType: 'Decimal',
    defaultValue: null,
    displayFormat: null,
    header: code,
    id: ordinal + 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    lookupRegistryDefId: null,
    ordinal,
    unitId: null,
    unitSymbol: null,
  };
}

const slice: TableSliceDto = {
  cellConfirmations: {},
  cellPermissions: {},
  periodKey: 202609,
  tableInstanceId: 1,
  columns: [column('C1', 0), column('C2', 1)],
  rows: [
    {
      cells: { C1: '1', C2: '2' },
      isOrphaned: false,
      label: null,
      ordinal: 0,
      rowKey: 'r1',
      rowVersion: 'v0',
      rowKind: 'Item' as const,
    },
  ],
};

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('DocumentGrid: нативна вставка RevoGrid погашена', () => {
  it('beforepasteapply скасовується, тож onPaste — єдиний шлях вставки', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(
        async () =>
          new Response(JSON.stringify(slice), { status: 200, headers: { 'Content-Type': 'application/json' } }),
      ),
    );

    render(
      <MantineProvider>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <DocumentGrid
            documentId={1}
            tableInstanceId={1}
            tableDefId={1}
            periodKey={202609}
            readOnly={false}
            allowsDynamicRows={false}
            maxDynamicRows={null}
          />
        </QueryClientProvider>
      </MantineProvider>,
    );

    const stub = await screen.findByTestId('revogrid-stub');

    // The event sent by `revogr-clipboard`: bubbles + composed + cancelable.
    const event = new CustomEvent('beforepasteapply', { bubbles: true, composed: true, cancelable: true });
    fireEvent(stub, event);

    expect(event.defaultPrevented).toBe(true);
    // A silently non-working prop: the wrapper does not subscribe to it.
    expect(props.current.onBeforepaste).toBeUndefined();
  });
});

import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { pendingCount, resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * fx-enter-type-lost (review L1): the sheet became read only (submitted, the period closed) while a value was on its way into the cell. The grid drew
 * the number, nobody saved it, and nobody said so. Now the grid does not draw it, and the person reads why.
 */
const warned = vi.hoisted(() => vi.fn());
vi.mock('@/shared/ui/notify', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/shared/ui/notify')>()), showWarning: warned }));
const handlers = vi.hoisted<{ edit?: ((event: unknown) => void) | undefined; range?: ((event: unknown) => void) | undefined }>(() => ({}));
vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { onBeforeedit?: (event: unknown) => void; onBeforerangeedit?: (event: unknown) => void }) => {
    handlers.edit = props.onBeforeedit;
    handlers.range = props.onBeforerangeedit;

    return (
      <div data-testid="revogrid-stub">
        <div className="edit-input-wrapper">
          <input data-testid="cell-editor" />
        </div>
      </div>
    );
  },
}));

function column(): ColumnDto {
  return {
    code: 'C1',
    dataType: 'Int',
    defaultValue: null,
    displayFormat: null,
    header: 'C1',
    id: 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    lookupRegistryDefId: null,
    ordinal: 0,
    unitId: null,
    unitSymbol: null,
  };
}

function slice(value: number, version: string): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [column()],
    rows: [
      {
        cells: { C1: value },
        isOrphaned: false,
        label: null,
        ordinal: 0,
        rowKey: 'r1',
        rowVersion: version,
        rowKind: 'Item' as const,
      },
    ],
  };
}

function grid(readOnly: boolean, client: QueryClient): JSX.Element {
  return (
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid
          documentId={1}
          tableInstanceId={1}
          tableDefId={1}
          periodKey={202609}
          readOnly={readOnly}
          allowsDynamicRows={false}
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>
  );
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  warned.mockClear();
  vi.unstubAllGlobals();
});

describe('DocumentGrid: the sheet became read only while a value was on its way', () => {
  it.each(['edit', 'range'] as const)('%s: not drawn, not saved, and it is said; an empty answer of a list stays silent', async (kind) => {
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(new Response(JSON.stringify(slice(1, 'v1')), { status: 200, headers: { 'Content-Type': 'application/json' } }))),
    );
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const view = render(grid(false, client));
    await screen.findByTestId('revogrid-stub');
    const send = (val: unknown): boolean => {
      const detail = kind === 'edit' ? { prop: 'C1', model: { __rowKey: 'r1' }, val } : { data: { 0: { C1: val } }, models: { 0: { __rowKey: 'r1', C1: 1 } } };
      const event = { detail, preventDefault: vi.fn() };
      handlers[kind]?.(event);

      return event.preventDefault.mock.calls.length > 0;
    };
    const editor = await screen.findByTestId('cell-editor');
    fireEvent.focusIn(editor);
    if (kind === 'edit') fireEvent.input(editor, { target: { value: '20' } });
    expect(send('20')).toBe(false);
    expect(warned).not.toHaveBeenCalled();

    view.rerender(grid(true, client));
    expect(send('20')).toBe(true);
    expect(warned).toHaveBeenCalledTimes(1);
    expect(warned).toHaveBeenCalledWith('⟦grid.editTurnedReadOnly⟧');
    expect(pendingCount()).toBe(0);
    if (kind === 'edit') {
      // Opened and left without a change: there is nothing that was not saved.
      fireEvent.focusIn(editor);
      expect(send('1')).toBe(true);
      expect(warned).toHaveBeenCalledTimes(1);
    }
    if (kind === 'edit') {
      expect(send(undefined)).toBe(true);
      expect(warned).toHaveBeenCalledTimes(1);
    }
  });
});

import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { historyOf, seaWaterRow } from '@/features/permits/history/__tests__/historyFixture';
import { cellSplitRequest, closeCellSplit } from '@/features/permits/history/splitRequest';
import { cancelAutosave } from '../autosave';
import { pendingSlice, resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * fx-small-findings AC-1: Enter on a month shared by two permits right after the page has opened. Which cells are shared comes ~0.4 s
 * after the cells themselves: the ordinary editor opened there, and what was typed into it was refused by the server.
 */
const grid = vi.hoisted(() => ({
  setCellEdit: vi.fn(async () => undefined),
  prevented: [] as boolean[],
  focused: { model: { __rowKey: 'R1' }, column: { prop: 'Feb' } } as unknown,
}));

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { onBeforeeditstart?: (event: unknown) => void; onAfteredit?: (event: { detail: unknown }) => void }) => {
    const start = (rowKey: string, val: string) => (event: { currentTarget: HTMLElement }): void => {
      const target = event.currentTarget.parentElement as HTMLElement;
      Object.assign(target, { setCellEdit: grid.setCellEdit, getFocused: async () => grid.focused });
      let prevented = false;
      props.onBeforeeditstart?.({
        detail: { prop: 'Feb', model: { __rowKey: rowKey }, rowIndex: 3, type: 'rgRow', val },
        target,
        preventDefault: () => {
          prevented = true;
        },
      });
      grid.prevented.push(prevented);
    };

    return (
      <div data-testid="revogrid-stub">
        <button type="button" onClick={start('R1', '')}>enter-shared</button>
        <button type="button" onClick={start('R2', '')}>enter-own</button>
        <button type="button" onClick={start('R1', '5')}>type</button>
        <button type="button" onClick={() => props.onAfteredit?.({ detail: { prop: 'Feb', model: { __rowKey: 'R1' }, val: '12.4' } })}>commit</button>
      </div>
    );
  },
}));

const column = (code: string, dataType: string, registry: number | null): unknown => ({
  code, dataType, defaultValue: null, displayFormat: null, header: code, id: code.length, isReadOnly: false, isRequired: false,
  isRequiredByMethodology: false, lookupRegistryDefId: registry, ordinal: 0, unitId: null, unitSymbol: null,
});
const row = (rowKey: string): unknown => ({ cells: { Permit: null, Feb: null }, isOrphaned: false, label: rowKey, ordinal: 0, rowKey, rowKind: 'Item', rowVersion: 'v1' });
const slice = {
  cellConfirmations: {}, cellPermissions: {}, periodKey: 202602, tableInstanceId: 1,
  columns: [column('Permit', 'Lookup', 55), column('Feb', 'Decimal', null)],
  rows: [row('R1'), row('R2')],
} as unknown as TableSliceDto;

const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

/** What the server answers to one number for a month of two permits. */
const refusal = {
  title: 'The month must be split between the permits', status: 422, detail: 'Not saved', errorCode: 'ECR-CELL-4225', correlationId: 'c1',
  messageKey: 'err.ECR-CELL-4225.splitRequired', rowKey: 'R1', month: '02.2026', permits: 'A / B', cells: [{ rowKey: 'R1', columnCode: 'Feb' }],
};

/** The grid with its cells on the screen and the permits still on their way. */
async function openGrid(): Promise<{ permitsArrive: (history?: Response) => Promise<void> }> {
  let answer: (response: Response) => void = () => undefined;
  const history = new Promise<Response>((resolve) => (answer = resolve));
  let asked = false;
  vi.stubGlobal('fetch', vi.fn(async (path: string, init?: RequestInit) => {
    if (init?.method === 'PATCH') return new Response(JSON.stringify(refusal), { status: 422, headers: { 'Content-Type': 'application/problem+json' } });
    if (path.includes('/permit-history')) {
      asked = true;

      return history;
    }
    if (path.includes('/entries')) return json([]);
    if (path.includes('/api/v1/registries')) return json([{ id: 55, code: 'WATER_PERMIT', kind: 'PermitType', isTemporal: false }]);

    return json(slice);
  }));
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <DocumentGrid documentId={7} tableInstanceId={1} tableDefId={701} periodKey={202602} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await screen.findByTestId('revogrid-stub');
  await waitFor(() => expect(asked).toBe(true), { timeout: 5_000 });

  return {
    permitsArrive: async (response = json(historyOf(seaWaterRow()))) => {
      await act(async () => {
        answer(response);
        await new Promise((resolve) => setTimeout(resolve, 50));
      });
    },
  };
}

const press = (name: string): void => {
  fireEvent.click(screen.getByRole('button', { name }));
};

afterEach(() => {
  cancelAutosave();
  resetPending();
  closeCellSplit();
  grid.setCellEdit.mockClear();
  grid.prevented.length = 0;
  grid.focused = { model: { __rowKey: 'R1' }, column: { prop: 'Feb' } };
  vi.unstubAllGlobals();
});

describe('DocumentGrid: Enter before it is known which cells are shared by two permits', () => {
  it('waits for the permits and opens the split of a shared cell', async () => {
    const { permitsArrive } = await openGrid();

    press('enter-shared');
    expect(grid.prevented).toEqual([true]);
    expect(cellSplitRequest()).toBeNull();

    await permitsArrive();
    await waitFor(() => expect(cellSplitRequest()).toMatchObject({ rowKey: 'R1', columnCode: 'Feb', tableDefId: 701 }));
    expect(grid.setCellEdit).not.toHaveBeenCalled();
  });

  it('opens the ordinary editor of any other cell as soon as it is known, a failed answer included', async () => {
    grid.focused = { model: { __rowKey: 'R2' }, column: { prop: 'Feb' } };
    const { permitsArrive } = await openGrid();
    press('enter-own');
    await permitsArrive(new Response('{}', { status: 500 }));

    await waitFor(() => expect(grid.setCellEdit).toHaveBeenCalledWith(3, 'Feb', 'rgRow'));
    expect(cellSplitRequest()).toBeNull();
  });

  // The answer takes longer than the page waits (2 s): the ordinary field opens, and one number is typed for the shared month.
  it('a very slow answer: the number is refused, kept, and the message opens the split window', async () => {
    const { permitsArrive } = await openGrid();
    press('enter-shared');
    await waitFor(() => expect(grid.setCellEdit).toHaveBeenCalledWith(3, 'Feb', 'rgRow'), { timeout: 5_000 });
    expect(cellSplitRequest()).toBeNull();

    press('commit');
    const split = await screen.findByTestId('save-error-split', undefined, { timeout: 10_000 });
    await permitsArrive();
    expect(pendingSlice(1, 202602).get('R1:Feb')?.value).toBe('12.4');

    fireEvent.click(within(split).getByRole('button'));
    expect(cellSplitRequest()).toMatchObject({ rowKey: 'R1', columnCode: 'Feb', tableDefId: 701 });
  }, 20_000);

  it('a typed character is never held, and the wait before it is over', async () => {
    const { permitsArrive } = await openGrid();
    press('enter-shared');
    press('type');
    expect(grid.prevented).toEqual([true, false]);

    await permitsArrive();
    expect(cellSplitRequest()).toBeNull();
    expect(grid.setCellEdit).not.toHaveBeenCalled();
  });

  it('opens nothing when the person has gone to another cell meanwhile', async () => {
    const { permitsArrive } = await openGrid();
    press('enter-shared');
    grid.focused = { model: { __rowKey: 'R2' }, column: { prop: 'Feb' } };

    await permitsArrive();
    expect(cellSplitRequest()).toBeNull();
    expect(grid.setCellEdit).not.toHaveBeenCalled();
  });
});

import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave, scheduleAutosave } from '../autosave';
import { pendingSlice, putPendingEdit, resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * fx-clear-required-cell, the screen: the server refuses to remove a stored value of a required column. The message names the
 * row and the column and offers to restore the value; the other cells of a cleared range are saved, with one message for all.
 *
 * Mutations: (1) the text without `clearedRequired`: only «cells with an error: 1»; (2) restoring without
 * `discardPendingEdit`: the edit stays unsaved.
 */

vi.mock('@revolist/react-datagrid', () => ({ RevoGrid: () => <div data-testid="revogrid-stub" /> }));

const column = (code: string, header: string, ordinal: number, isRequired: boolean): Record<string, unknown> => ({
  code,
  dataType: 'Text',
  defaultValue: null,
  displayFormat: null,
  header,
  id: ordinal + 1,
  isReadOnly: false,
  isRequired,
  isRequiredByMethodology: false,
  lookupRegistryDefId: null,
  ordinal,
  unitId: null,
  unitSymbol: null,
});

const row = (rowKey: string, ordinal: number): Record<string, unknown> => ({
  cells: { C1: 'a', C2: 'b' },
  isOrphaned: false,
  label: `Row ${rowKey}`,
  ordinal,
  rowKey,
  rowKind: 'Item',
  rowVersion: 'v1',
});

const slice = {
  cellConfirmations: {},
  cellPermissions: {},
  periodKey: 202609,
  tableInstanceId: 1,
  columns: [column('C1', 'Flow', 0, true), column('C2', 'Note', 1, false)],
  rows: [row('R1', 0), row('R2', 1)],
} as unknown as TableSliceDto;

interface Sent {
  rows: { rowKey: string; cells: { columnCode: string }[] }[];
}

/** The server refuses every request that carries a cell of the required column, and names those cells. */
function mockServer(problem?: Record<string, unknown> & { status: number }): Sent[] {
  const sent: Sent[] = [];
  vi.stubGlobal('fetch', async (_path: string, init?: RequestInit) => {
    if (init?.method !== 'PATCH') return Response.json(slice);

    const body = JSON.parse(String(init.body)) as Sent;
    sent.push(body);
    const refused = body.rows.flatMap((r) => r.cells.filter((c) => c.columnCode === 'C1').map(() => r.rowKey));
    if (refused.length === 0) return Response.json({ appliedCells: 1, rowVersions: {}, validation: [], recalculationJobId: null });

    if (problem !== undefined) {
      return new Response(JSON.stringify({ title: 'Refused', ...problem }), {
        status: problem.status,
        headers: { 'Content-Type': 'application/problem+json' },
      });
    }

    return new Response(
      JSON.stringify({
        title: 'Unprocessable',
        status: 422,
        errorCode: 'ECR-CELL-0422',
        messageKey: 'err.ECR-CELL-0422.validationBlocked',
        cellCount: String(refused.length),
        cells: refused.map((rowKey) => ({ rowKey, columnCode: 'C1', ruleCode: 'ECR-CELL-0422', message: 'Column «Flow» is required.' })),
      }),
      { status: 422, headers: { 'Content-Type': 'application/problem+json' } },
    );
  });

  return sent;
}

async function clear(cells: readonly (readonly [string, string])[]): Promise<void> {
  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentGrid documentId={1} tableInstanceId={1} tableDefId={1} periodKey={202609} readOnly={false} allowsDynamicRows={false} maxDynamicRows={null} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await screen.findByTestId('revogrid-stub');
  for (const [rowKey, columnCode] of cells) {
    putPendingEdit(1, 202609, { rowKey, columnCode, value: null, isEmpty: true, baseVersion: 'v1', before: columnCode === 'C1' ? 'a' : 'b' });
  }
  scheduleAutosave();
}

const kept = (): Promise<HTMLElement> => waitFor(() => screen.getByTestId('required-kept'), { timeout: 5_000 });

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('DocumentGrid: a required cell cannot be cleared', () => {
  it('names the row and the column and restores the saved value', async () => {
    mockServer();
    await clear([['R1', 'C1']]);

    const message = await kept();
    expect(message.textContent).toContain('grid.requiredKept.single (column=Flow, row=Row R1)');
    expect(message.textContent).not.toContain('validationBlocked');

    await userEvent.setup().click(within(message).getByRole('button', { name: /grid.requiredKept.restore⟧/ }));
    expect(pendingSlice(1, 202609).size).toBe(0);
    await waitFor(() => expect(screen.queryByTestId('required-kept')).toBeNull());
    expect(screen.queryByRole('alert')).toBeNull();
  });

  // The advice «restore it or type a new value» helps only against the check of the required value; a new value would be refused too.
  it.each([
    ['a missing right', { status: 403, errorCode: 'ECR-ACCS-0403', messageKey: 'err.ECR-ACCS-0403.deniedCells', detail: 'You have no right to change this cell.', deniedCount: '1' }],
    ['an approved month', { status: 409, errorCode: 'ECR-DOC-0409', messageKey: 'err.ECR-DOC-0409.monthApproved', detail: 'The month is approved.' }],
    [
      'a conflict',
      { status: 409, errorCode: 'ECR-CELL-0409', messageKey: 'err.ECR-CELL-0409.batchStale', detail: 'Somebody else has changed the cell.', conflicts: [{ rowKey: 'R1', columnCode: 'C1' }] },
    ],
    [
      'another rule of the same cell',
      {
        status: 422,
        errorCode: 'ECR-CELL-0422',
        messageKey: 'err.ECR-CELL-0422.validationBlocked',
        cells: [{ rowKey: 'R1', columnCode: 'C1', ruleCode: 'FLOW-CHECK', message: 'Flow must match the meter.' }],
      },
    ],
    [
      'an unreadable value elsewhere in the column',
      { status: 422, errorCode: 'ECR-CELL-0422', messageKey: 'err.ECR-CELL-0422.mismatch', detail: 'The column expects a number.', columnCode: 'C1' },
    ],
  ])('%s keeps its own text', async (_reason, problem) => {
    mockServer(problem);
    await clear([['R1', 'C1']]);

    await waitFor(() => expect(screen.getAllByRole('alert').length).toBeGreaterThan(0), { timeout: 5_000 });
    expect(screen.queryByTestId('required-kept')).toBeNull();
    expect(document.body.textContent).not.toContain('grid.requiredKept');
    expect(document.body.textContent).toContain('detail' in problem ? problem.detail : 'Flow must match the meter.');
    expect(pendingSlice(1, 202609).size).toBe(1);
  });

  it('a cleared range: the other cells are saved, one message names all required ones', async () => {
    const sent = mockServer();
    await clear([
      ['R1', 'C1'],
      ['R1', 'C2'],
      ['R2', 'C1'],
      ['R2', 'C2'],
    ]);

    await waitFor(() => expect(sent).toHaveLength(2), { timeout: 5_000 });
    expect(sent[1]!.rows.flatMap((r) => r.cells.map((c) => `${r.rowKey}:${c.columnCode}`)).sort()).toEqual(['R1:C2', 'R2:C2']);
    await waitFor(() => expect(pendingSlice(1, 202609).size).toBe(2));

    const message = await kept();
    expect(screen.getAllByTestId('required-kept')).toHaveLength(1);
    expect(message.textContent).toContain('grid.requiredKept.several (count=2, cells=Flow · Row R1; Flow · Row R2)');
    await userEvent.setup().click(within(message).getByRole('button', { name: /grid.requiredKept.restoreAll \(count=2\)/ }));
    expect(pendingSlice(1, 202609).size).toBe(0);
  });
});

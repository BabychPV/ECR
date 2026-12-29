import { type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, screen, waitFor, within } from '@testing-library/react';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { useDocumentPending } from '../documentPending';
import { markConfirmed, resetConfirmed } from '@/features/grid/confirmedEdits';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';
import { renderKeepMounted } from '@/test/closedDialogProbe';

/**
 * B149, group "null guard in the handler": confirming an edit outside the access window (`FR-2.16`) — single
 * ("confirm edit") and batch ("batch confirm") — after closing (the dialog is still in the DOM) does not apply the edit a second time.
 *
 * The request dialog button does not send by itself: it marks the cells "confirmed" (`markConfirmed`) and applies
 * the edit, while `PATCH` is built by autosave. So the probe counts BOTH consequences: `markConfirmed` calls (how many
 * times the handler really fired) and `PATCH` to the server.
 *
 * Probe (a real grid with a RevoGrid stub, `keepMountedModalsTheme`): "Proceed" → dialog closed → click on
 * "Proceed" of the closed dialog. CLOSED: `onConfirmEdit` — `if (confirmRequest === null) return`;
 * `onConfirmBatch` — `request?.apply()` on `null`. One `markConfirmed`, one `PATCH`.
 *
 * ⚠ Waiting is real time (autosave debounce 500 ms), as in `DocumentGrid.batchConfirm.test.tsx`:
 * the result does not depend on timing, it only waits until autosave has run.
 */

vi.mock('@/features/grid/confirmedEdits', async (importOriginal) => {
  const real = await importOriginal<typeof import('@/features/grid/confirmedEdits')>();

  return { ...real, markConfirmed: vi.fn(real.markConfirmed) };
});

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: {
    onBeforeedit?: (event: { detail: unknown; preventDefault: () => void }) => void;
    onBeforerangeedit?: (event: { detail: unknown; preventDefault: () => void }) => void;
    onAfteredit?: (event: { detail: unknown }) => void;
  }) => (
    <div data-testid="revogrid-stub">
      <button
        type="button"
        onClick={() => {
          const detail = { data: { 0: { C1: 9, C2: 9 }, 1: { C1: 9, C2: 9 } }, models: { 0: { __rowKey: 'r1' }, 1: { __rowKey: 'r2' } }, type: 'rgRow' };
          let prevented = false;
          props.onBeforerangeedit?.({ detail, preventDefault: () => (prevented = true) });
          if (!prevented) props.onAfteredit?.({ detail });
        }}
      >
        fill
      </button>
      <button
        type="button"
        onClick={() => {
          const detail = { prop: 'C1', model: { __rowKey: 'r1' }, val: '5' };
          let prevented = false;
          props.onBeforeedit?.({ detail, preventDefault: () => (prevented = true) });
          if (!prevented) props.onAfteredit?.({ detail });
        }}
      >
        edit-one
      </button>
    </div>
  ),
}));

const Table = 4;
const Period = 202609;

function column(code: string, ordinal: number): ColumnDto {
  return {
    code,
    dataType: 'Int',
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
  cellConfirmations: { 'r1:C1': 'Outside the permit window', 'r2:C1': 'Outside the permit window' },
  cellPermissions: {},
  periodKey: Period,
  tableInstanceId: Table,
  columns: [column('C1', 0), column('C2', 1)],
  rows: ['r1', 'r2'].map((rowKey, ordinal) => ({
    cells: { C1: 1, C2: 2 },
    isOrphaned: false,
    label: null,
    ordinal,
    rowKey,
    rowKind: 'Item',
    rowVersion: 'v1',
  })),
};

const patches: string[][] = [];

function mockServer(): void {
  patches.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (_path: string, init?: RequestInit) => {
      if (init?.method === 'PATCH') {
        const request = JSON.parse(String(init.body)) as { rows: { rowKey: string; cells: { columnCode: string }[] }[] };
        patches.push(request.rows.flatMap((row) => row.cells.map((cell) => `${row.rowKey}:${cell.columnCode}`)).sort());

        return new Response(
          JSON.stringify({ appliedCells: 1, rowVersions: Object.fromEntries(request.rows.map((row) => [row.rowKey, 'v2'])), validation: [] }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      return new Response(JSON.stringify(slice), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
}

function Host(): JSX.Element {
  useDocumentPending(12);

  return (
    <DocumentGrid
      documentId={12}
      tableInstanceId={Table}
      tableDefId={1}
      periodKey={Period}
      readOnly={false}
      allowsDynamicRows={false}
      maxDynamicRows={null}
    />
  );
}

async function wait(ms: number): Promise<void> {
  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, ms));
  });
}

const Proceed = /grid\.confirmProceed/;

async function proceedTwice(trigger: string): Promise<void> {
  mockServer();
  renderKeepMounted(<Host />);
  fireEvent.click(await screen.findByRole('button', { name: trigger }));

  const dialog = await screen.findByRole('dialog');
  const proceed = within(dialog).getByRole('button', { name: Proceed });
  fireEvent.click(proceed);
  await waitFor(() => {
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  // Click on "Proceed" of a dialog that closed: the node is in place.
  expect(proceed.isConnected).toBe(true);
  fireEvent.click(proceed);
  await wait(900);
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  resetConfirmed();
  vi.mocked(markConfirmed).mockClear();
  vi.unstubAllGlobals();
});

describe('B149: DocumentGrid — підтвердження правки, що закрилося, не застосовує її вдруге', () => {
  it('confirm edit: один markConfirmed і один PATCH', async () => {
    await proceedTwice('edit-one');

    expect(vi.mocked(markConfirmed)).toHaveBeenCalledTimes(1);
    expect(patches).toEqual([['r1:C1']]);
  });

  it('batch confirm: один markConfirmed і один PATCH усього пакета', async () => {
    await proceedTwice('fill');

    expect(vi.mocked(markConfirmed)).toHaveBeenCalledTimes(1);
    expect(patches).toEqual([['r1:C1', 'r1:C2', 'r2:C1', 'r2:C2']]);
  });
});

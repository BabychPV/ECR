import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { useDocumentPending } from '../documentPending';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * `V-15`: Ctrl+Y (Redo) from the keyboard saved nothing, although the Redo
 * button worked.
 *
 * ⛔ The cause is a stale handler: `onKeyDown` had dependencies `[pending, save]`
 * without `applyHistory`, so it held the `applyHistory` (and with it `data`) of the render
 * where it was created. Undo/redo save BYPASSING the edit store, `pending` does not change after
 * them, and the handler was not updated: Ctrl+Y saved with the old
 * row version (server — `409`) or, if the handler remembered the first render
 * without a slice, did not save at all.
 *
 * ⚠ The proof is via the row VERSION in the request: the mock server issues a new one each time, and redo
 * must go with the one the PREVIOUS (undo) patch returned.
 */

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { onAfteredit?: (event: { detail: unknown }) => void }) => (
    <div data-testid="revogrid-stub" tabIndex={0}>
      <button
        type="button"
        onClick={() => props.onAfteredit?.({ detail: { prop: 'C1', model: { __rowKey: 'r1' }, val: '5' } })}
      >
        simulate-edit
      </button>
    </div>
  ),
}));

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [
      {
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
      },
    ],
    rows: [
      { cells: { C1: 1 }, isOrphaned: false, label: null, ordinal: 0, rowKey: 'r1', rowKind: 'Item', rowVersion: 'v1' },
    ],
  };
}

const patches: { baseVersion: string | null; value: unknown }[] = [];

function mockServer(): void {
  patches.length = 0;
  let version = 1;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (_path: string, init?: RequestInit) => {
      if (init?.method === 'PATCH') {
        const request = JSON.parse(String(init.body)) as {
          rows: { baseVersion: string | null; cells: { value: unknown }[] }[];
        };
        const row = request.rows[0];
        patches.push({ baseVersion: row?.baseVersion ?? null, value: row?.cells[0]?.value });

        // ⚠ Like a real server: someone else's (stale) version is a conflict.
        if (row?.baseVersion !== `v${String(version)}`) {
          return new Response(
            JSON.stringify({ title: 'c', status: 409, errorCode: 'ECR-CELL-0409', correlationId: 'c', conflicts: [] }),
            { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
          );
        }

        version += 1;

        return new Response(
          JSON.stringify({ appliedCells: 1, rowVersions: { r1: `v${String(version)}` }, validation: [] }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      return new Response(JSON.stringify(sliceFixture()), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

function Host(): JSX.Element {
  useDocumentPending(1);

  return (
    <DocumentGrid
      documentId={1}
      tableInstanceId={1}
      tableDefId={1}
      periodKey={202609}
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

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('V-15: Ctrl+Z / Ctrl+Y з клавіатури зберігають', () => {
  // ⚠ Mark FR-3.3: NOT proven by mutation (permission classifier,
  // 2026-09-27/28; human decision — hand in with a note).
  it('ФВ-3.3: правка → Ctrl+Z → Ctrl+Y: кожен крок — запит з актуальною версією рядка', async () => {
    mockServer();
    render(
      <MantineProvider>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <Host />
        </QueryClientProvider>
      </MantineProvider>,
    );

    const grid = await screen.findByTestId('revogrid-stub');

    fireEvent.click(screen.getByRole('button', { name: 'simulate-edit' }));
    await wait(900);
    expect(patches).toEqual([{ baseVersion: 'v1', value: 5 }]);

    fireEvent.keyDown(grid, { key: 'z', ctrlKey: true });
    await wait(100);
    expect(patches[1]).toEqual({ baseVersion: 'v2', value: 1 });

    fireEvent.keyDown(grid, { key: 'y', ctrlKey: true });
    await wait(100);

    // ⛔ Here is the defect: redo went with `v2` — the version BEFORE undo.
    expect(patches[2]).toEqual({ baseVersion: 'v3', value: 5 });

    // And the next Ctrl+Z is also a real step, not an empty one.
    fireEvent.keyDown(grid, { key: 'z', ctrlKey: true });
    await wait(100);
    expect(patches[3]).toEqual({ baseVersion: 'v4', value: 1 });
  });
});

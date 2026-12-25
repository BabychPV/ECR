import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { pendingSlice, resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';
import { planPaste } from '../clipboard';
// The grid loads it when it mounts; here it must be ready at the first paste.
import '../pastePlan';

// Paste counter: "one paste = one clipboard parse" (no double one from gate + bodyPaste).
vi.mock('@/features/grid/clipboard', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/features/grid/clipboard')>();

  return { ...original, planPaste: vi.fn(original.planPaste) };
});

/**
 * AN-39 / L8-16: Ctrl+V 70-250 ms after Enter (a macro, a scanner) pasted into the PREVIOUS
 * cell - focus had not moved yet, and the native `paste` is not queued in keyCommitGate.
 * Now the paste is deferred until the end of the commit window.
 *
 * The grid stub carries the editor wrapper: Enter in it opens the delay window (250 ms) and closes the editor, as in the real grid
 * (a paste over an editor that is still open belongs into its field: `keyCommitGate.test.ts`).
 */
vi.mock('@revolist/react-datagrid', async () => {
  const { useState } = await import('react');

  return {
    RevoGrid: () => {
      const [open, setOpen] = useState(true);

      return (
        <div data-testid="revogrid-stub">
          {open && (
            <div className="edit-input-wrapper">
              <input data-testid="editor-input" onKeyDown={(event) => { if (event.key === 'Enter') setOpen(false); }} />
            </div>
          )}
        </div>
      );
    },
  };
});

const column: ColumnDto = {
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

const slice: TableSliceDto = {
  cellConfirmations: {},
  cellPermissions: {},
  periodKey: 202609,
  tableInstanceId: 4,
  columns: [column],
  rows: [{ cells: { C1: 1 }, isOrphaned: false, label: null, ordinal: 0, rowKey: 'r1', rowKind: 'Item', rowVersion: 'v1' }],
};

async function show(): Promise<HTMLElement> {
  vi.stubGlobal(
    'fetch',
    // A save on its way: these tests look at what the paste put into the store, before the server has it.
    vi.fn(async (_url: string, init?: RequestInit) => init?.method === 'PATCH' ? new Promise<Response>(() => undefined) : new Response(JSON.stringify(slice), { status: 200, headers: { 'Content-Type': 'application/json' } })),
  );

  render(
    <MantineProvider>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentGrid
          documentId={12}
          tableInstanceId={4}
          tableDefId={1}
          periodKey={202609}
          readOnly={false}
          allowsDynamicRows={false}
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return screen.findByTestId('revogrid-stub');
}

async function wait(ms: number): Promise<void> {
  await act(async () => {
    await new Promise((resolve) => setTimeout(resolve, ms));
  });
}

function paste(stub: HTMLElement): void {
  fireEvent.paste(stub, { clipboardData: { getData: () => '7' } });
}

afterEach(() => {
  vi.mocked(planPaste).mockClear();
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('L8-16: Ctrl+V одразу після Enter', () => {
  it('контроль: без вікна коміту вставка застосовується одразу', async () => {
    const stub = await show();

    paste(stub);

    expect(pendingSlice(4, 202609).size).toBe(1);
  });

  it('у вікні коміту вставка чекає його кінця, а потім застосовується', async () => {
    const stub = await show();

    fireEvent.keyDown(screen.getByTestId('editor-input'), { key: 'Enter' });
    paste(stub);

    // ⛔ Focus has not moved yet: applying now = writing into the previous cell.
    expect(pendingSlice(4, 202609).size).toBe(0);

    await wait(500);

    expect(pendingSlice(4, 202609).size).toBe(1);
    // One paste = one parse (not a double one from gate + the native path).
    expect(vi.mocked(planPaste)).toHaveBeenCalledTimes(1);
  });
});

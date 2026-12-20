import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * Finding 2 (High, Stage 1): "NOT SAVED — SEE THE ERROR ABOVE" pointed into
 * emptiness - the real, localized server reason ("Column "C1" expects a
 * number.", `ECR-CELL-0422`, `422 Unprocessable Entity`) was lost in an
 * unhandled promise rejection that only the developer console sees.
 *
 * ⛔ It proves exactly THE SAME path as Stage 1: a failed attempt to save a cell
 * → a banner with the REAL server text appears where previously there was
 * only a stub.
 *
 * ⚠ RevoGrid is mocked, as in `DocumentGrid.a11y-status.test.tsx` (the real
 * web component only gets in the way in jsdom), but here the stub is INTERACTIVE: the button
 * calls `onAfteredit` the same way the real RevoGrid would after a
 * confirmed cell edit (Tab or Enter - both go through the same
 * path, `applyEditedValue`).
 */

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { onAfteredit?: (event: { detail: unknown }) => void }) => (
    <div data-testid="revogrid-stub">
      <button
        type="button"
        onClick={() =>
          props.onAfteredit?.({
            detail: { prop: 'C1', model: { __rowKey: 'r1' }, val: 'abc' },
          })
        }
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
        dataType: 'Decimal',
        defaultValue: null,
        displayFormat: null,
        header: 'Колонка 1',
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
      {
        cells: { C1: 321 },
        isOrphaned: false,
        label: null,
        ordinal: 0,
        rowKey: 'r1',
        rowKind: 'Item',
        rowVersion: 'v1',
      },
    ],
  };
}

/** The same text as Stage 1: `422` with a specific, localized message. */
const SERVER_MESSAGE = 'Колонка «C1» очікує число.';

function mockServer(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (_path: string, init?: RequestInit) => {
      if (init?.method === 'PATCH') {
        return new Response(
          JSON.stringify({
            title: 'Помилка валідації',
            status: 422,
            detail: SERVER_MESSAGE,
            errorCode: 'ECR-CELL-0422',
            correlationId: 'c1',
            columnCode: 'C1',
            // The server localizes this rejection (`CellValueReader`, `U-02`).
            messageKey: 'err.ECR-CELL-0422.expectsNumber',
            expected: 'число',
            actualKind: 'String',
          }),
          { status: 422, headers: { 'Content-Type': 'application/problem+json' } },
        );
      }

      return new Response(JSON.stringify(sliceFixture()), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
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
}

afterEach(() => {
  // ⛔ `D14-12`: unsaved edits live in the document's MODULE store and
  // outlive the end of the test - like the batch scheduled by the debounce. Without
  // a reset, one scenario's edit would end up in the next one's `PATCH`.
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('DocumentGrid: справжня причина відмови показується (Q-30x)', () => {
  it('невдале збереження показує РЕАЛЬНИЙ текст сервера, не лише заглушку "NOT SAVED"', async () => {
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');

    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'simulate-edit' }));

    // ✎ `U-16`: the "Save (N)" button no longer exists before a failure - saving
    // is done by autosave (500 ms debounce, `autosave.ts`), and the button
    // appears only AFTER a failure and is called "retry". So the path
    // here is now the same as the user's: edit → autosave →
    // failure.

    // ⛔ This is the proof of the fix: previously under the stub "NOT SAVED — SEE THE ERROR
    // ABOVE" there was NOTHING - this text simply did not exist in the DOM. Now it
    // appears, verbatim as the server answered.
    await waitFor(
      () => {
        expect(screen.getByText(SERVER_MESSAGE)).toBeTruthy();
      },
      { timeout: 5_000 },
    );
  });

  it('успішне повторне збереження прибирає банер помилки', async () => {
    mockServer();
    show();

    await screen.findByTestId('revogrid-stub');

    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'simulate-edit' }));

    // ✎ `U-16`: the first attempt is made by autosave, and its failure
    // brings the retry button into play.
    await waitFor(() => expect(screen.getByText(SERVER_MESSAGE)).toBeTruthy(), {
      timeout: 5_000,
    });

    // The next attempt (the same edit) is accepted by the server this time.
    vi.stubGlobal(
      'fetch',
      vi.fn(async (_path: string, init?: RequestInit) => {
        if (init?.method === 'PATCH') {
          return new Response(
            JSON.stringify({ appliedCells: 1, rowVersions: { r1: 'v2' }, validation: [] }),
            { status: 200, headers: { 'Content-Type': 'application/json' } },
          );
        }

        return new Response(JSON.stringify(sliceFixture()), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }),
    );

    await user.click(await screen.findByRole('button', { name: /grid\.retrySave/ }));

    await waitFor(() => {
      expect(screen.queryByText(SERVER_MESSAGE)).toBeNull();
    });
  });
});

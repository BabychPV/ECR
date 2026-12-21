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
 * `U-16`: the panel's main button no longer contradicts the working model.
 *
 * ⛔ What there was. The save model in the grid is AUTOSAVE (`autosave.ts`):
 * a correct edit after Enter arrives by itself, "Saved" blinks nearby. And above the
 * grid there was a "Save (0)" button, always visible and disabled;
 * its counter appeared EXACTLY when the server rejected an edit —
 * "Save (1)" next to "NOT SAVED". That is, the label promised "this many changes await
 * saving" but showed "this many changes failed to save".
 *
 * ⛔ The chosen model (one, and it is verified here): autosave
 * remains the only way to save, and the button appears ONLY when there is
 * something to do by hand — after a refusal — and names exactly that: "Retry save (N)".
 *
 * ⚠ So both assertions go through REAL autosave (500 ms
 * debounce, real timers), not through a button click: a button click
 * would prove nothing about the model — it was the only path in the old test.
 *
 * ⚠ RevoGrid is replaced by an interactive stub — the same technique as in
 * `DocumentGrid.saveError.test.tsx`: the button calls `onAfteredit` the same way as the
 * real grid after a confirmed cell edit.
 */

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: (props: { onAfteredit?: (event: { detail: unknown }) => void }) => (
    <div data-testid="revogrid-stub">
      <button
        type="button"
        onClick={() =>
          props.onAfteredit?.({
            detail: { prop: 'C1', model: { __rowKey: 'r1' }, val: '42' },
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

/** How many times the server received `PATCH` — "retry" is measured by it. */
let patches = 0;

/** A server that accepts the edit (ordinary, successful autosave path). */
function mockAcceptingServer(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (_path: string, init?: RequestInit) => {
      if (init?.method === 'PATCH') {
        patches += 1;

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
}

/** A server that rejects the edit — exactly the case from `cell-text-into-number.png`. */
function mockRejectingServer(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (_path: string, init?: RequestInit) => {
      if (init?.method === 'PATCH') {
        patches += 1;

        return new Response(
          JSON.stringify({
            title: 'Помилка валідації',
            status: 422,
            detail: 'Колонка «C1» очікує число.',
            errorCode: 'ECR-CELL-0422',
            correlationId: 'c1',
            columnCode: 'C1',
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

/** Any save button in the panel — both old and new. */
function saveLikeButton(): HTMLElement | null {
  return screen.queryByRole('button', { name: /grid\.(save|retrySave)/ });
}

/** Autosave — a real 500 ms debounce, so the wait is longer than usual. */
const AutosaveTimeoutMs = 5_000;

afterEach(() => {
  // ⛔ `D14-12`: the edit store and the debounce plan are module-level — they survive the test.
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  patches = 0;
});

describe('U-16 · кнопка збереження і модель автозбереження', () => {
  it('правка, яку сервер прийняв: зберігається сама, кнопки збереження немає взагалі', async () => {
    mockAcceptingServer();
    show();

    await screen.findByTestId('revogrid-stub');

    // ⛔ The button is absent even before the edit: "Save (0)", always visible and disabled, —
    // was exactly the label that promised something false.
    expect(saveLikeButton()).toBeNull();

    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'simulate-edit' }));

    // ⛔ Nobody pressed "save": `PATCH` is sent by autosave.
    await waitFor(() => expect(patches).toBe(1), { timeout: AutosaveTimeoutMs });

    // ⛔ And after success there is no button either: offering to "save" what is already
    // saved is exactly the contradiction this suite was written for.
    await waitFor(() => expect(saveLikeButton()).toBeNull(), { timeout: AutosaveTimeoutMs });
  });

  it('правку відхилено: з\'являється кнопка ПОВТОРУ з лічильником, і вона повторює', async () => {
    mockRejectingServer();
    show();

    await screen.findByTestId('revogrid-stub');

    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'simulate-edit' }));

    await waitFor(() => expect(patches).toBe(1), { timeout: AutosaveTimeoutMs });

    /*
     * ⛔ Specifically `grid.retrySave`, not `grid.save`. The catalog in component
     * tests is empty, so `t()` returns `⟦key (count=1)⟧` — i.e. the button name
     * shows both the key and the counter. The key is checked together with the
     * counter on purpose: "1" under the label "Save" and "1" under the label
     * "Retry save" are two DIFFERENT assertions, and the defect was exactly in which of
     * them was shown.
     */
    const retry = await screen.findByRole(
      'button',
      { name: /grid\.retrySave/ },
      { timeout: AutosaveTimeoutMs },
    );

    expect(retry.textContent).toContain('count=1');
    expect(screen.queryByRole('button', { name: /grid\.save\b/ })).toBeNull();

    // ⛔ The button is not decorative: it really sends the edit again.
    await user.click(retry);
    await waitFor(() => expect(patches).toBe(2), { timeout: AutosaveTimeoutMs });
  });
});

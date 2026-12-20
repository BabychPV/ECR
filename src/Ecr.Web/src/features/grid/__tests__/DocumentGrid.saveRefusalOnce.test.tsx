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
 * `U-17`: one refusal — one message.
 *
 * ⛔ What there was. The same refusal stood on screen twice side by side: in the button row —
 * "NOT SAVED — SEE THE ERROR ABOVE" in large red, and directly BELOW
 * it — the frame "Not saved — see the error above" and then the reason itself. Both
 * texts were drawn by ONE key (`grid.saveError`), so they could not
 * help coinciding, and the upper one even pointed "above" to what is actually below.
 *
 * ⛔ Why DIFFERENT keys are checked, not "the badge disappeared". The mark in the button
 * row stays deliberately: the banner may be scrolled away, and `role="alert"` on
 * the mark is held by `DocumentGrid.a11y-status.test.tsx`. The defect was not that
 * there are two places, but that both said THE SAME sentence.
 *
 * ⚠ The catalog in component tests is empty, so `t()` returns `⟦key⟧` — which is
 * why here you can see WHICH key draws each of the two places. That the seed texts themselves
 * differ and do not refer "above" is proven by `saveRefusalTexts.test.ts` nearby.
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

const SERVER_MESSAGE = 'Колонка «C1» очікує число.';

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

function mockRejectingServer(): void {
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
            // The server localizes this refusal (`CellValueReader`, `U-02`).
            messageKey: 'err.ECR-CELL-0422.expectsNumber',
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

/** Autosave — a real 500 ms debounce. */
const AutosaveTimeoutMs = 5_000;

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('U-17 · відмова збереження не друкується двічі', () => {
  it('позначка в рядку кнопок і банер причини — РІЗНІ тексти, не один ключ двічі', async () => {
    mockRejectingServer();
    show();

    await screen.findByTestId('revogrid-stub');

    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: 'simulate-edit' }));

    // The reason (server text) appears — this is the single banner.
    await waitFor(() => expect(screen.getByText(SERVER_MESSAGE)).toBeTruthy(), {
      timeout: AutosaveTimeoutMs,
    });

    const mark = document.querySelector('[data-save-status="error"]');

    expect(mark, 'позначка відмови в рядку кнопок має лишитися').not.toBeNull();

    const markText = (mark?.textContent ?? '').trim();

    // ⛔ Exactly what used to break: the mark was drawn with the key `grid.saveError` —
    // the same as the banner title below.
    expect(markText).toContain('grid.saveFailedMark');
    expect(markText).not.toContain('grid.saveError');

    // ⛔ And from the other side: the banner title did not lose its key, i.e. the two
    // places did not "merge" by both becoming a mark.
    const banner = screen.getByText(SERVER_MESSAGE).closest('[role="alert"]');

    expect(banner, 'банер із причиною має бути').not.toBeNull();
    expect(banner?.textContent ?? '').toContain('grid.saveError');

    /*
     * ⛔ The main assertion in one line: neither of the two texts is a copy of
     * the other. Without it the test would stay green if the key were renamed and
     * the catalog value left as the same sentence.
     */
    expect(markText).not.toBe((banner?.textContent ?? '').trim());
  });
});

import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { DocumentGrid } from '../DocumentGrid';

/**
 * A registry failure in a `Lookup` cell looked like "the registry was not populated".
 *
 * ⛔ This is the only place of the "failed request = no data" class that is seen every day by the
 * OPERATOR, not the administrator. A failure of `GET /api/v1/registries` (or
 * `…/entries`) left the dropdown in the cell empty and said nothing. The operator
 * read this as "the configurator did not enter any records" — and then either stopped filling in
 * with a false complaint, or, since the cell degrades to a text field,
 * typed the value by hand: a string that is not in the registry went into the document.
 *
 * ⚠ The degradation itself is CORRECT and kept: the comment in `gridColumns`
 * explains that the editor must not fail while the registry is loading or while the column is
 * configured without one. The defect was that the third case — the server
 * REFUSED — fell into the same branch with no trace on screen.
 */

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => <div data-testid="revogrid-stub" />,
}));

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [
      {
        code: 'SRC',
        dataType: 'Lookup',
        defaultValue: null,
        displayFormat: null,
        header: 'Джерело',
        id: 1,
        isReadOnly: false,
        isRequired: false,
        isRequiredByMethodology: false,
        // ⚠ Specifically a non-empty `lookupRegistryDefId`: without it the grid does not request
        // registries at all, and the test would stay green on any code.
        lookupRegistryDefId: 42,
        ordinal: 0,
        unitId: null,
        unitSymbol: null,
      },
    ],
    rows: [
      {
        cells: { SRC: null },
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

const RegistriesRefusal = {
  type: 'about:blank',
  title: 'Internal Server Error',
  status: 500,
  detail: 'перелік довідників прочитати не вдалося',
  errorCode: 'ECR-SYS-0500',
  correlationId: 'cid-lookup-1',
  // ⚠ Without this marker the detail does not reach the screen (human decision on
  // language, `problemText.ts`) — and the test is exactly about the person seeing the cause.
  messageKey: 'err.ECR-SYS-0500.unexpected',
};

function mockServer(registriesFail: boolean): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input).split('?')[0] ?? '';

      if (path.endsWith('/api/v1/registries')) {
        return registriesFail
          ? new Response(JSON.stringify(RegistriesRefusal), {
              status: 500,
              headers: { 'Content-Type': 'application/problem+json' },
            })
          : new Response(JSON.stringify([{ id: 42, code: 'SOURCES', nameL10n: { values: {} } }]), {
              status: 200,
              headers: { 'Content-Type': 'application/json' },
            });
      }

      if (path.includes('/api/v1/registries/') && path.endsWith('/entries')) {
        return new Response(JSON.stringify([]), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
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
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('DocumentGrid: відмова довідника не виглядає як «довідник порожній»', () => {
  it('сервер відмовив — на екрані причина з кодом, а не мовчазний порожній список', async () => {
    mockServer(true);
    show();

    await screen.findByTestId('revogrid-stub');

    /*
     * ⛔ The main assertion. Before the fix there was NOTHING here: a `registriesList`
     * failure left `lookupEntriesByRegistryId` an empty map, and
     * this grid's only `AsyncBoundary` guards just `slice.error`, i.e. a completely
     * different request.
     */
    const alert = await waitFor(() => screen.getByRole('alert'));

    expect(alert.textContent ?? '').toContain('перелік довідників прочитати не вдалося');
    expect(alert.textContent ?? '').toContain('ECR-SYS-0500');
  });

  it('сітка при цьому ЛИШАЄТЬСЯ робочою — відмова довідника не забирає таблицю', async () => {
    /*
     * ⚠ A mirror, and not a formal one here. The temptation "to show the error" is to
     * lift it into `AsyncBoundary` and hide the whole grid. That would be worse than
     * silence: one column with a registry would make the whole sheet
     * unfillable, even though the other columns work.
     */
    mockServer(true);
    show();

    /*
     * ⛔ The order here is half of the proof, and the first edition of this case did not
     * have it. I simply asked whether the grid exists — and it did, because at that moment
     * the registry failure had not yet arrived. The mutation "lift `lookupError` into
     * `AsyncBoundary`" (i.e. hide the whole grid) left the test GREEN.
     *
     * ⚠ So we first wait for the banner — that is the moment when the failure is already in
     * state — and only AFTER that ask about the grid.
     */
    await waitFor(() => screen.getByRole('alert'));

    expect(screen.getByTestId('revogrid-stub')).toBeTruthy();
    expect(screen.getByRole('button', { name: /grid\.undo/ })).toBeTruthy();
  });

  it('довідник приїхав — банера немає', async () => {
    mockServer(false);
    show();

    await screen.findByTestId('revogrid-stub');

    // ⚠ Wait specifically for quiet: `getByRole` right after mount would be
    // green even on broken code, because the request is still in flight.
    await waitFor(() => {
      expect(screen.getByRole('button', { name: /grid\.undo/ })).toBeTruthy();
    });

    expect(screen.queryByRole('alert')).toBeNull();
  });
});

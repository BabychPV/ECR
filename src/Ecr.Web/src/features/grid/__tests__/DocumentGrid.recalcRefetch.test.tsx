import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { TableSliceDto } from '@/api/types';
import { cancelAutosave } from '../autosave';
import { resetPending } from '../pendingStore';
import { useDocumentCalcStatus } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import { DocumentGrid } from '../DocumentGrid';

/**
 * D-1 / CL-01 (DoD): after a cell edit - zero slice `GET`s while the recalculation
 * job is running, and exactly ONE when it has finished. Without it the computed
 * columns stayed old until F9, although the status said "Recalculated".
 */

vi.mock('@revolist/react-datagrid', () => ({
  RevoGrid: () => <div data-testid="revogrid-stub" />,
}));

// The page handles the end of one job once, so every test (and every retry of it) has a job of its own, whatever ran before.
const job = vi.hoisted(() => ({ id: '', number: 42 }));

vi.mock('@/features/grid/useCellPatch', async () => {
  const actual = await vi.importActual<typeof import('@/features/grid/useCellPatch')>('@/features/grid/useCellPatch');
  return {
    ...actual,
    useCellPatch: () => ({
      patch: vi.fn(),
      rowVersions: {},
      isPending: false,
      conflicts: [],
      status: 'saved',
      recalculationJobId: job.id,
    }),
  };
});

function sliceFixture(total: number): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202601,
    tableInstanceId: 1,
    columns: [
      {
        code: 'C1', dataType: 'Decimal', defaultValue: null, displayFormat: null, header: 'К1',
        id: 1, isReadOnly: false, isRequired: false, isRequiredByMethodology: false,
        lookupRegistryDefId: null, ordinal: 0, unitId: null, unitSymbol: null,
      },
    ],
    rows: [
      {
        cells: { C1: total }, isOrphaned: false, label: null, ordinal: 0,
        rowKey: 'r1', rowKind: 'Item', rowVersion: 'v1',
      },
    ],
  };
}

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

function stubFetch(jobState: string, failReread = false): { slices: () => number; jobs: () => number } {
  let slices = 0;
  let jobs = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('/api/v1/jobs/')) {
        jobs += 1;
        return json({ state: jobState });
      }
      if (url.includes('/calc-status')) return json({ calculatedAt: null, resultsStale: false, activeJobs: [], staleMonths: [] });
      if (!url.includes('/tables/')) return json([]);
      slices += 1;
      if (failReread && slices > 1) return new Response(JSON.stringify({ status: 500, title: 'boom' }), { status: 500, headers: { 'Content-Type': 'application/json' } });
      return json(sliceFixture(slices));
    }),
  );
  return { slices: () => slices, jobs: () => jobs };
}

/** The header of the page asks for the calculation state; the line above the table says «Recalculated» by the same answer (F80). */
function Header(): null {
  useDocumentCalcStatus(1, 202601, false);
  return null;
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <Header />
        <DocumentGrid
          documentId={1} tableInstanceId={1} tableDefId={1} periodKey={202601}
          readOnly={false} allowsDynamicRows={false} maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

beforeEach(() => {
  job.number += 1;
  job.id = `IFormulaRecalculationJob#${String(job.number)}`;
});

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
});

describe('DocumentGrid: зріз після перерахунку (D-1, CL-01)', () => {
  it('задача завершилась — рівно один додатковий GET зрізу', async () => {
    const calls = stubFetch('Succeeded');
    show();

    await waitFor(() => expect(calls.slices()).toBe(2));
    // Give time for an extra refetch, if there is one.
    await new Promise((resolve) => setTimeout(resolve, 300));
    expect(calls.slices()).toBe(2);
  });

  // Огляд #1502, L1: перечитати не вдалося — «Recalculated» над старими числами було б неправдою.
  it('перечитування впало — замість «Recalculated» сказано, що нових чисел не прочитано', async () => {
    stubFetch('Succeeded', true);
    show();

    await waitFor(() => expect(document.querySelector('[data-recalc-status="notRead"]')?.textContent).toBe('⟦grid.recalculatedNotRead⟧'));
    expect(document.querySelector('[data-recalc-status="succeeded"]')).toBeNull();
    expect(screen.getAllByRole('button', { name: '⟦common.retry⟧' }).length).toBeGreaterThan(0);
  });

  it('задача ще йде — зріз не перезапитується (опитування задачі було)', async () => {
    const calls = stubFetch('Running');
    show();

    await screen.findByTestId('revogrid-stub');
    await waitFor(() => expect(calls.jobs()).toBeGreaterThan(0));
    await new Promise((resolve) => setTimeout(resolve, 300));
    expect(calls.slices()).toBe(1);
  });
});

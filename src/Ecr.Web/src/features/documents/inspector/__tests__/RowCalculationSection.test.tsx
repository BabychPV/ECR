import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import { RowCalculationSection, rowCalculationItems, type RowCalculationStatus } from '../RowCalculationSection';

/**
 * ✎ R3 row-active-condition F2 (AC-8, human 29.11 Q1): the inspector shows «counted by / not counted by» of the row from
 * what the run stored — a row excluded by some methodologies only is «Partly» (information, not an issue). No status
 * (no rule / not calculated) or an error — no section. Mutation: render nothing for `notCountedBy` — red.
 */
const Row = { documentId: 96, periodKey: 202601, tableInstanceId: 570, rowKey: 'R1' };

const Partly: RowCalculationStatus = {
  status: 'Partly',
  statusLabel: 'Partly',
  countedBy: [{ methodologyId: 1, code: 'FUEL_COMB', reason: null }],
  notCountedBy: [
    { methodologyId: 2, code: 'FLARING', reason: 'inactive' },
    { methodologyId: 3, code: 'VENTING', reason: 'emptyStatus' },
  ],
};

const requested: string[] = [];

function serve(status: number, body: unknown): void {
  requested.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string) => {
      requested.push(url);
      return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <RowCalculationSection row={Row} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('RowCalculationSection', () => {
  it('shows the status, who counted the row and who did not with the reason — for exactly this row', async () => {
    serve(200, Partly);
    show();

    expect(await screen.findByText(/inspector\.rowCalc\.title/)).toBeTruthy();
    expect(document.querySelector('[data-inspector-row-calc="Partly"]')).not.toBeNull();
    expect(screen.getByText('FUEL_COMB')).toBeTruthy();
    expect(requested).toHaveLength(1);
    expect(requested[0]).toContain('/api/v1/documents/96/calculation-row-status?');
    expect(requested[0]).toContain('periodKey=202601');
    expect(requested[0]).toContain('tableInstanceId=570');
    expect(requested[0]).toContain('rowKey=R1');
  });

  it('builds a not-counted line per methodology with its own reason', () => {
    const items = rowCalculationItems(Partly);
    expect(items.map((i) => i.label)).toEqual([
      expect.stringMatching(/inspector\.rowCalc\.status/),
      expect.stringMatching(/inspector\.rowCalc\.countedBy/),
      expect.stringMatching(/inspector\.rowCalc\.notCountedBy/),
    ]);
    expect(String(items[2]?.value)).toMatch(/inspector\.rowCalc\.reasonInactive.*inspector\.rowCalc\.reasonEmpty/);
    expect(String(items[0]?.value)).toMatch(/inspector\.rowCalc\.Partly/);
  });

  it('no status (no rule or not calculated) — no section', async () => {
    serve(200, { status: null, statusLabel: '', countedBy: [], notCountedBy: [] });
    show();

    await waitFor(() => expect(requested).toHaveLength(1));
    expect(screen.queryByText(/inspector\.rowCalc\.title/)).toBeNull();
  });

  it('a refusal (404) is quiet', async () => {
    serve(404, { errorCode: 'ECR-DOC-0404' });
    show();

    await waitFor(() => expect(requested).toHaveLength(1));
    expect(screen.queryByText(/inspector\.rowCalc\.title/)).toBeNull();
  });
});

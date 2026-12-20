import { afterEach, describe, expect, it, vi, beforeEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { CalculationResultsPanel } from '@/features/methodologies/CalculationResultsPanel';
import { testTheme } from '@/test/render';

/**
 * Methodology results panel: fourth UX round (F-02, F-05, F-21).
 *
 * ⛔ Reproduced on the stand: after a recalculation the panel was not refreshed until the
 * page was reloaded (it lived under a key nobody invalidates), after
 * input changes it showed old numbers as current, and values had 16 digits and the
 * version was shown as an identifier.
 */

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

function mockServer(results: () => unknown[]): { resultCalls: () => number } {
  let calls = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = String(input).split('?')[0] ?? '';

      if (path.endsWith('/api/v1/units')) {
        return json([{ id: 8, code: 't', nameL10n: { values: {} } }]);
      }

      if (path.endsWith('/calculation-results')) {
        calls += 1;
        return json(results());
      }

      return json(null);
    }),
  );

  return { resultCalls: () => calls };
}

function row(value: string, isStale = false): Record<string, unknown> {
  return {
    sourceRowKey: 'R1',
    outputCode: 'EMISSION',
    value,
    unitId: 8,
    substanceEntryId: null,
    methodologyVersionId: 5,
    methodologyCode: 'R4F_M1',
    methodologyVersion: '1.1.0',
    isStale,
    calculatedAt: '2026-09-24T22:18:58Z',
    inputsChangedAt: isStale ? '2026-09-24T23:00:00Z' : null,
  };
}

function show(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <CalculationResultsPanel documentId={19} periodKey={202609} />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return client;
}

// ✎ ui-sheet-bottom: the block is collapsed by default: these tests check the CONTENT, so they expand it by a person's choice.
beforeEach(() => {
  window.localStorage.setItem('ecr.calcResults.collapsed', '0');
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('CalculationResultsPanel: четвертий раунд UX', () => {
  /**
   * Mutation: restore the key `['calculation-results', …]`: invalidation
   * of the document does not touch the panel, there is no second request.
   */
  it('інвалідація документа й періоду (завершений перерахунок) перечитує панель', async () => {
    // ✎ 12.11: the panel no longer prints numbers (the list is in the "all months" overview), so freshness is seen from the counter.
    let list = [row('20')];
    const server = mockServer(() => list);
    const client = show();

    await waitFor(() => expect(screen.getByTestId('calc-results-count').textContent).toBe('· 1'));
    expect(server.resultCalls()).toBe(1);

    list = [row('20'), row('25')];
    await client.invalidateQueries({ queryKey: ['document', 19, 202609] });

    await waitFor(() => expect(screen.getByTestId('calc-results-count').textContent).toBe('· 2'));
    expect(server.resultCalls()).toBe(2);
  });

  /** Mutation: remove the `isStale` banner: stale numbers are shown as current. */
  it('застарілі результати позначено банером (F-05)', async () => {
    mockServer(() => [row('20', true)]);
    show();

    await waitFor(() => expect(document.querySelector('[data-results-stale]')).not.toBeNull());
  });

  it('свіжі результати банера не мають', async () => {
    mockServer(() => [row('20', false)]);
    show();

    await screen.findByTestId('calc-results-open-year');
    expect(document.querySelector('[data-results-stale]')).toBeNull();
  });
});

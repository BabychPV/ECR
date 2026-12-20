import { afterEach, describe, expect, it, vi, beforeEach } from 'vitest';
import { act, render, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { CalculationResultsPanel } from '@/features/methodologies/CalculationResultsPanel';
import { RecalculateHintId, calculationResultsKey } from '@/features/methodologies/calculationResultsKey';
import { testTheme } from '@/test/render';

/**
 * After an import: the "stale" banner and the "Recalculate" toast. As soon as the recalculation has finished and
 * the results have been re-read (fresh), the banner disappears and the toast is removed - it does not hang until a reload.
 */

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

function row(isStale: boolean): unknown {
  return {
    sourceRowKey: 'R1',
    outputCode: 'CO2',
    value: '20',
    unitId: 8,
    substanceEntryId: null,
    methodologyVersionId: 5,
    methodologyCode: 'HSE301',
    methodologyVersion: '1.0.0',
    isStale,
    calculatedAt: '2026-09-30T10:00:00Z',
    inputsChangedAt: isStale ? '2026-09-30T11:00:00Z' : null,
    changedRegistries: null,
  };
}

// ✎ ui-sheet-bottom: the block is collapsed by default - these tests check the CONTENT, so they expand it by a human choice.
beforeEach(() => {
  window.localStorage.setItem('ecr.calcResults.collapsed', '0');
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('CalculationResultsPanel: скидання «застаріло» після перерахунку', () => {
  it('свіжі результати прибирають банер і знімають тост підказки імпорту', async () => {
    let stale = true;
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const path = String(input).split('?')[0] ?? '';
        if (path.endsWith('/api/v1/units')) return json([{ id: 8, code: 't', nameL10n: { values: {} } }]);
        if (path.endsWith('/calculation-results')) return json([row(stale)]);
        return json(null);
      }),
    );
    const hide = vi.spyOn(notifications, 'hide');
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={client}>
          <CalculationResultsPanel documentId={19} periodKey={202609} />
        </QueryClientProvider>
      </MantineProvider>,
    );

    await waitFor(() => expect(document.querySelector('[data-results-stale]')).not.toBeNull());
    expect(hide).not.toHaveBeenCalled();

        // Completion of the recalc job: SheetActions invalidates `['document', id, period]`.
    stale = false;
    await act(async () => {
      await client.invalidateQueries({ queryKey: calculationResultsKey(19, 202609).slice(0, 3) });
    });

    await waitFor(() => expect(document.querySelector('[data-results-stale]')).toBeNull());
        // ⛔ Mutation: remove the `useEffect` with `notifications.hide` - the toast stays, the test is red.
    expect(hide).toHaveBeenCalledWith(RecalculateHintId);
  });
});

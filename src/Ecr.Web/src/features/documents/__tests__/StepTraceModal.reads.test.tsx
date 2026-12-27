import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { StepTraceModal } from '@/features/documents/StepTraceModal';
import { testTheme } from '@/test/render';

/**
 * What a step read from other tables stands with its inputs: one line per read with the table, the columns and the value; a single row by
 * its name or number, several rows by their count. What is not listed is said.
 */

interface Read {
  readonly table: string | null;
  readonly columns: readonly { readonly name: string; readonly month: number | null }[];
  readonly rows: number;
  readonly row: string | null;
  readonly rowNumber: number | null;
  readonly value: string | null;
  readonly unit: string | null;
  readonly times: number;
}

const sum: Read = {
  table: 'Purchased volumes',
  columns: [{ name: 'Volume', month: 2 }],
  rows: 3,
  row: null,
  rowNumber: null,
  value: '6',
  unit: null,
  times: 1,
};

async function show(step: Record<string, unknown>): Promise<string> {
  vi.stubGlobal(
    'fetch',
    vi.fn(
      async () =>
        new Response(
          JSON.stringify({
            runId: 900,
            recordedMethodologyIds: [41],
            notRecordedMethodologyIds: [],
            truncated: false,
            steps: [
              {
                id: 1, stepOrder: 1, stepCode: 'Y', expression: 'Sum(G.V[2])', value: '6', error: null, failed: false,
                masked: null, substanceEntryId: null, inputs: [], ...step,
              },
            ],
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        ),
    ),
  );
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <StepTraceModal
          target={{
            documentId: 55, periodKey: 202609, tableInstanceId: 101, rowKey: 'R6', label: 'Row 6', stepCode: 'Y', methodologyId: 41,
          }}
          onClose={vi.fn()}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
  await waitFor(() => expect(screen.getAllByTestId('step-trace-step')).toHaveLength(1));

  return screen.getByTestId('step-trace-step').textContent ?? '';
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('StepTraceModal: reads of other tables', () => {
  it('names the table, the column, how many rows and what the formula got', async () => {
    const text = await show({ reads: [sum] });

    expect(screen.getAllByTestId('step-trace-read')).toHaveLength(1);
    expect(text).toContain('Purchased volumes');
    expect(text).toContain('Volume');
    expect(text).toContain('document.stepTrace.readRows (count=3)');
    expect(text).not.toContain('document.stepTrace.noInputs');
  });

  it('names a single row by its name, or by its number', async () => {
    const text = await show({
      reads: [
        { ...sum, rows: 1, row: 'Station A', unit: 't' },
        { ...sum, rows: 1, rowNumber: 2 },
      ],
    });

    expect(text).toContain('Station A');
    expect(text).toContain('document.unmatchedRows.row (row=2)');
    expect(text).not.toContain('document.stepTrace.readRows');
  });

  it('gives no single value for a read with different results', async () => {
    const text = await show({ reads: [{ ...sum, value: null, times: 4 }] });

    expect(text).toContain('document.stepTrace.readTimes (count=4)');
  });

  it('says what is not listed', async () => {
    const text = await show({ readsLeftOut: true, readsHidden: true });

    expect(text).toContain('document.stepTrace.readsLeftOut');
    expect(text).toContain('document.stepTrace.readsHidden');
    expect(text).not.toContain('document.stepTrace.noInputs');
  });
});

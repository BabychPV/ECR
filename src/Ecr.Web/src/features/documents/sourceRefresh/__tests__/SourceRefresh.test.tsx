import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider, Menu } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { testTheme } from '@/test/render';
import { calcStatusKey, CalcStatusIdlePollMs, calcStatusPollMs } from '../../calcStatus/useDocumentCalcStatus';
import type { DocumentCalcStatus } from '../../calcStatus/calcStatusModel';
import { SourceRefreshItem, SourceRefreshLine } from '../SourceRefresh';

const api = vi.hoisted(() => vi.fn<(url: string, init?: { method?: string; body?: string }) => Promise<unknown>>());
vi.mock('@/api/client', async (original) => ({ ...(await original<typeof import('@/api/client')>()), apiFetch: api }));

const props = { documentId: 7, sheetDefId: 3, sheetCopyId: null, periodKey: 202605, statusPeriodKey: 202601 } as const;
type Refresh = NonNullable<DocumentCalcStatus['sourceRefresh']>;
const refreshOf = (state: string, partial: Partial<Refresh> = {}): Refresh => ({ state, percent: 40, sources: 'Meters', failedAt: null, ...partial });
const statusOf = (sourceRefresh: Refresh | null): DocumentCalcStatus =>
  ({ activeJobs: [], staleMonths: [], calculatedAt: null, resultsStale: false, sourceRefresh }) as unknown as DocumentCalcStatus;

let client: QueryClient;
function show(refresh: Refresh | null): void {
  client.setQueryData(calcStatusKey(7, 202601), statusOf(refresh));
  render(
    <QueryClientProvider client={client}>
      <MantineProvider theme={testTheme}>
        <SourceRefreshLine {...props} />
        <Menu opened withinPortal={false}>
          <Menu.Dropdown>
            <SourceRefreshItem {...props} />
          </Menu.Dropdown>
        </Menu>
      </MantineProvider>
    </QueryClientProvider>,
  );
}

const item = (): HTMLElement => screen.getByTestId('document-source-refresh');
const posts = () => api.mock.calls.filter(([, init]) => init?.method === 'POST');

beforeEach(() => {
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  api.mockReset();
  api.mockImplementation((_url, init) =>
    Promise.resolve(init?.method === 'POST' ? { jobId: 'j', joined: false } : { available: true, deniedKey: null, lastValuesAt: '2026-12-24T03:10:00Z' }),
  );
});
afterEach(cleanup);

describe('the newest values of the source', () => {
  it('says how old the values are and asks for the chosen month', async () => {
    show(null);
    expect(screen.queryByTestId('source-refresh-line')).toBeNull();
    await waitFor(() => expect(item().textContent).toContain('workflow.sourceRefresh.lastValues'));
    fireEvent.click(item());
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(JSON.parse(posts()[0]![1]!.body!)).toEqual({ sheetDefId: 3, periodKey: 202605, sheetCopyId: null });
  });

  it('is not possible: the reason stands in the item and a click sends nothing', async () => {
    api.mockResolvedValue({ available: false, deniedKey: 'err.ECR-DOC-0409.sourceRefreshApproved', lastValuesAt: null });
    show(null);
    await waitFor(() => expect(item().textContent).toContain('err.ECR-DOC-0409.sourceRefreshApproved'));
    expect(item().getAttribute('aria-disabled')).toBe('true');
    fireEvent.click(item());
    expect(posts()).toHaveLength(0);
  });

  it('runs: the line says the step and that approval waits, a second press is not offered, the state is asked every second', () => {
    show(refreshOf('Reading'));
    const line = screen.getByTestId('source-refresh-line');
    expect(line.textContent).toContain('workflow.sourceRefresh.reading');
    expect(line.textContent).toContain('workflow.sourceRefresh.holds');
    expect(item().getAttribute('aria-disabled')).toBe('true');
    expect(calcStatusPollMs(statusOf(refreshOf('Writing')), false, null, 0)).toBe(1000);
    expect(calcStatusPollMs(statusOf(refreshOf('Failed')), false, null, 0)).toBe(CalcStatusIdlePollMs);
  });

  it('did not come: the source is named and it can be asked again', async () => {
    show(refreshOf('Failed'));
    expect(screen.getByTestId('source-refresh-line').textContent).toContain('workflow.sourceRefresh.failed');
    fireEvent.click(screen.getByTestId('source-refresh-again'));
    await waitFor(() => expect(posts()).toHaveLength(1));
  });

  it('ends: the document and its open tables are read again', async () => {
    const table = queryKeys.slices.frame(5, 202605);
    client.setQueryData(table, { columns: [] });
    show(refreshOf('Writing'));
    expect(client.getQueryState(table)?.isInvalidated).toBe(false);
    const again = vi.spyOn(client, 'invalidateQueries');
    client.setQueryData(calcStatusKey(7, 202601), statusOf(null));
    await waitFor(() => expect(again).toHaveBeenCalledWith({ queryKey: ['document', 7] }));
    await waitFor(() => expect(client.getQueryState(table)?.isInvalidated).toBe(true));
  });
});

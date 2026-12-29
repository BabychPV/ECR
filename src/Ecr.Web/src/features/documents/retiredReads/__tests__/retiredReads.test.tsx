import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import { buildDocumentIssues } from '../../issues/documentIssuesModel';
import type { RetiredFieldReads } from '../api';
import RetiredReadsNotice from '../RetiredReadsNotice';
import { retiredReadIssues } from '../retiredReadIssues';

/** A month given back reads a registry field retired since. Invented names. */
const read = (field: string): RetiredFieldReads['items'][number] => ({
  readerName: [{ values: { en: 'Sheet' } }, { values: { en: 'Total' } }],
  fieldName: { values: { en: field } },
  registryName: { values: { en: 'Pumps' } },
  retiredAt: '2026-03-01T09:00:00Z',
  mayRead: false,
  periodKeys: [202601],
});

const reads = (fields: readonly string[], monthApproved = false): RetiredFieldReads => ({
  items: fields.map(read),
  canBringBack: false,
  monthApproved,
});

function show(body: unknown): ReturnType<typeof vi.fn> {
  const fetch = vi.fn(() => Promise.resolve(new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } })));
  vi.stubGlobal('fetch', fetch);
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient()}>
        <RetiredReadsNotice documentId={5} periodKey={202601} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  return fetch;
}

afterEach(() => vi.unstubAllGlobals());

describe('retired fields read by a month', () => {
  it('are lines of Issues that are not counted, for a month that is not approved, one for a reader and field', () => {
    const issues = buildDocumentIssues({
      tables: [],
      periodKey: 202601,
      yearLayout: false,
      messages: null,
      calc: [],
      needsInput: [],
      attention: [],
      edited: new Set(),
      names: { rowLabel: () => '', columnLabel: () => '' } as never,
      retired: retiredReadIssues(reads(['Area', 'Depth']), false),
    });

    expect(issues.items).toEqual([]);
    expect(issues.noted?.map((item) => [item.kind, item.severity, item.target])).toEqual([
      ['source', 'warning', null],
      ['source', 'warning', null],
    ]);
    expect(issues.noted![0]!.problem).toContain('inspector.issues.retired.problem');
    expect(issues.noted![0]!.why).toContain('inspector.issues.retired.ask');
  });

  it('are not entries of an approved month: it does not change', () => {
    expect(retiredReadIssues(reads(['Area'], true), false)).toEqual([]);
  });

  it('are named before the month is given back, also when it is approved', async () => {
    const fetch = show(reads(['Area', 'Depth', 'Kind', 'Load'], true));

    const notice = await screen.findByTestId('reopen-retired-reads');
    expect(notice.textContent).toContain('workflow.reopenRetired');
    expect(fetch).toHaveBeenCalledTimes(1);
  });

  it('say nothing when no retired field is read', async () => {
    const fetch = show(reads([]));

    await waitFor(() => expect(fetch).toHaveBeenCalled());
    expect(screen.queryByTestId('reopen-retired-reads')).toBeNull();
  });
});

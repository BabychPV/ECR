import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { WorkflowHistory } from '@/features/workflow/WorkflowHistory';
import type { WorkflowEvent } from '@/features/workflow/api';
import { language, loadCatalog, setLanguage } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { readSeedSql } from '@/test/seedSql';

/** The consumer of `GET /api/v1/documents/{id}/workflow/history` (`BE-11b`). */
function respond(events: WorkflowEvent[]): ReturnType<typeof vi.fn> {
  const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
    const url = typeof input === 'string' ? input : input.toString();

    if (!url.includes('/api/v1/documents/7/workflow/history?periodKey=202601')) {
      throw new Error(`Немає мока для ${url}`);
    }

    return new Response(JSON.stringify(events), {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    });
  });

  vi.stubGlobal('fetch', fetchMock);

  return fetchMock;
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <WorkflowHistory documentId={7} periodKey={202601} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const Rejected: WorkflowEvent = {
  action: 'Reject',
  at: '2026-04-01T06:00:00Z',
  byDisplayName: 'Olena Koval',
  fromState: 'Submitted',
  reason: 'total mismatch',
  sheetCode: 'S1',
  stepOrdinal: null,
  toState: 'Rejected',
  approvedBySubmitter: false,
};

/** D-440: the same user submitted and approved - a mark in the log. */
const SelfApproved: WorkflowEvent = {
  action: 'Approve',
  at: '2026-04-01T07:00:00Z',
  byDisplayName: 'Olena Koval',
  fromState: 'Submitted',
  reason: null,
  sheetCode: 'S1',
  stepOrdinal: null,
  toState: 'Approved',
  approvedBySubmitter: true,
};

afterEach(() => {
  vi.unstubAllGlobals();
});

/** The page has the tables of the document already; the log takes the names of the sheets from them. */
describe('WorkflowHistory: names and actions', () => {
  const table = (sheetCode: string, name: string) => ({
    tableInstanceId: 1, tableDefId: 1, sheetDefId: 1, sheetCode, sheetNameL10n: { values: { en: name } }, sheetOrdinal: 1, copyOrdinal: 1, sheetCopyId: null,
  });

  it('shows the name of the sheet, not its code, and says that the sheet was returned', async () => {
    const returned: WorkflowEvent = { ...SelfApproved, action: 'Reopen', fromState: 'Approved', toState: 'Draft', reason: 'late data', approvedBySubmitter: false };
    respond([returned, { ...returned, sheetCode: 'S9' }]);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document-tables', 7, 202601], [table('S1', 'Flaring of gas')]);

    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={client}>
          <WorkflowHistory embedded documentId={7} periodKey={202601} />
        </QueryClientProvider>
      </MantineProvider>,
    );

    const [named, unknown] = await screen.findAllByTestId('workflow-history-event');
    expect(named!.textContent).toContain('Flaring of gas');
    expect(named!.textContent).not.toContain('S1');
    expect(named!.textContent).toContain('⟦workflow.historyAction.Reopen⟧');
    // A sheet the page has no tables of: the code is better than nothing.
    expect(unknown!.textContent).toContain('S9');
  });
});

describe('WorkflowHistory', () => {
  it('згорнутий блок не робить запиту; розгорнутий показує подію', async () => {
    const fetchMock = respond([Rejected]);
    show();

    const toggle = screen.getByRole('button', { name: '⟦workflow.history⟧' });
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    expect(fetchMock).not.toHaveBeenCalled();

    fireEvent.click(toggle);

    const row = await screen.findByTestId('workflow-history-event');
    expect(fetchMock).toHaveBeenCalledTimes(1);

    // States as badges, the moment as `<time>` with the exact value, the reason as text.
    expect([...row.querySelectorAll('[data-status-state]')].map((b) => b.getAttribute('data-status-state')))
      .toEqual(['Submitted', 'Rejected']);
    expect(row.querySelector('time')?.getAttribute('dateTime')).toBe(Rejected.at);
    expect(row.textContent).toContain('Olena Koval');
    expect(row.textContent).toContain('total mismatch');
  });

  it('D-440: погодження автором подання позначене «погоджено автором подання», інші події — ні', async () => {
    respond([SelfApproved, Rejected]);
    show();

    fireEvent.click(screen.getByRole('button', { name: '⟦workflow.history⟧' }));

    const rows = await screen.findAllByTestId('workflow-history-event');
    expect(rows).toHaveLength(2);
    expect(rows[0]?.textContent).toContain('⟦workflow.historyApprovedBySubmitter⟧');
    expect(rows[1]?.textContent).not.toContain('⟦workflow.historyApprovedBySubmitter⟧');
  });

  it('порожня історія прибирає блок зовсім, разом із кнопкою', async () => {
    respond([]);
    show();

    fireEvent.click(screen.getByRole('button', { name: '⟦workflow.history⟧' }));

    await waitFor(() => expect(screen.queryByTestId('workflow-history')).toBeNull());
    expect(screen.queryByRole('button', { name: '⟦workflow.history⟧' })).toBeNull();
  });
});

describe('WorkflowHistory (embedded, діалог «More → History»)', () => {
  function showEmbedded(): void {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={client}>
          <WorkflowHistory embedded documentId={7} periodKey={202601} />
        </QueryClientProvider>
      </MantineProvider>,
    );
  }

  it('без кнопки-перемикача: подію видно одразу', async () => {
    respond([Rejected]);
    showEmbedded();

    expect(await screen.findByText('Olena Koval')).toBeTruthy();
    expect(screen.queryByRole('button')).toBeNull();
  });

  it('порожній журнал — текстом, а не порожнім діалогом', async () => {
    respond([]);
    showEmbedded();

    expect(await screen.findByTestId('workflow-history-empty')).toBeTruthy();
  });

  /** The texts of the seed, so what is read here is what a person reads. */
  function seedCatalog(lang: string): Record<string, string> {
    const row = new RegExp(`\\(N'(workflow\\.[^']+)',\\s*N'${lang}',\\s*N'((?:[^']|'')*)'`, 'g');
    return Object.fromEntries([...readSeedSql().matchAll(row)].map((m) => [m[1] ?? '', (m[2] ?? '').replaceAll("''", "'")]));
  }

  it.each(['en', 'ru', 'kz'])('the approval of an out-of-date sheet and the counts of a source are told in words (%s)', async (lang) => {
    const catalog = seedCatalog(lang);
    const fact = { i: 1, s: 'S1', t: { en: 'Flows' }, m: 202512, w: 'Integration' };
    const events: WorkflowEvent[] = [
      { ...SelfApproved, reason: `outOfDate=${JSON.stringify({ k: 'neverCalculated', n: 1, h: 2, s: [fact] })}` },
      { ...Rejected, action: 'SourceRefreshed', reason: 'cells=12' },
      Rejected,
    ];
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      return new Response(JSON.stringify(url.includes('/workflow/history') ? events : { version: `test-${lang}`, strings: catalog }), {
        status: 200, headers: { 'Content-Type': 'application/json' },
      });
    }));
    const before = language();
    await loadCatalog(lang, 'private');
    setLanguage(lang);
    try {
      showEmbedded();
      const rows = (await screen.findAllByTestId('workflow-history-event')).map((row) => row.textContent);
      const said = (key: string): string => catalog[key] ?? `no ${key} in the seed`;
      expect(rows[0]).toContain(said('workflow.outOfDate.historyNeverCalculated'));
      expect(rows[0]).toContain(said('workflow.outOfDate.partly'));
      expect(rows[0]).toContain(said('workflow.outOfDate.hidden').replace('{count}', '2'));
      expect(rows[1]).toContain(said('workflow.sourceRefreshed.cells').replace('{count}', '12'));
      expect(rows[2]).toContain('total mismatch');
      expect(rows.join()).not.toMatch(/outOfDate=|cells=/);
    } finally {
      // The texts stay in the module, and the other tests of this file read the keys: in another order they would find words.
      vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ version: 'none', strings: {} }), {
        status: 200, headers: { 'Content-Type': 'application/json' },
      })));
      await loadCatalog(lang, 'private');
      setLanguage(before);
    }
  });
});

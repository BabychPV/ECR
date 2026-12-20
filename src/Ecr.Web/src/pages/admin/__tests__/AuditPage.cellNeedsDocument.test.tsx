import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { AuditPage } from '@/pages/admin/AuditPage';
import { FilterDebounceMs } from '@/shared/ui/useDebouncedFilter';
import { testTheme } from '@/test/render';

/**
 * «Row key»/«Column» without «Document» do not go into the request.
 *
 * ⛔ Live stand (2026-09-24): after the debounce, typing `R12345` without a document
 * left exactly one request - and it was guaranteed `422 ECR-REQ-0422`: the row key is
 * unique only within a document (`AuditController.Cells`). Now there is no such
 * request, and the reason is visible: the explanation `audit.cellHint` under the row of
 * filters is highlighted.
 *
 * ⛔ Mutation proof: in `AuditPage` set `cellNeedsDocument = false` -
 * the first test sees a request with `rowKey=R12345` and goes red; remove `active`
 * in `FilterHints` - the visible-reason check goes red.
 */

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const SlowEnvTimeout = 400_000;

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

/** Every cell log request as `URLSearchParams`. */
function count(): URLSearchParams[] {
  const seen: URLSearchParams[] = [];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = new URL(String(input), 'http://x');

      if (url.pathname === '/api/v1/audit/cells') seen.push(url.searchParams);
      if (url.pathname === '/api/v1/me') return json({ permissions: [], denies: [], grants: {} });
      // audit-filters-live D2: «Document» - a choice from the document list by name/code.
      if (url.pathname === '/api/v1/documents') return json({ items: [{ id: 7, projectId: 1, businessKey: 'DOC-7' }], nextCursor: null });

      return json({ items: [], nextCursor: null, totalCount: 0 });
    }),
  );

  return seen;
}

function show(path: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={[path]}>
        <QueryClientProvider client={client}>
          <AuditPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

const settle = (): Promise<void> => new Promise((resolve) => setTimeout(resolve, FilterDebounceMs * 2));

const activeHint = (): Element | null => document.querySelector('[data-filter-hint-active="true"]');

describe('AuditPage: адреса комірки без документа', () => {
  it(
    'набір у «Row key» без «Document» — 0 запитів, і видно чому',
    async () => {
      const seen = count();
      const user = userEvent.setup();
      show('/admin/audit');

      const rowKey = await screen.findByRole('textbox', { name: '⟦audit.rowKey⟧' }, { timeout: SlowEnvTimeout });
      await waitFor(() => expect(seen).toHaveLength(1));
      expect(activeHint()).toBeNull();

      await user.type(rowKey, 'R12345');
      await settle();

      expect((rowKey as HTMLInputElement).value).toBe('R12345');
      expect(seen).toHaveLength(1);
      expect(seen.some((query) => query.has('rowKey'))).toBe(false);
      expect(activeHint()?.textContent).toBe('⟦audit.cellHint⟧');
    },
    SlowEnvTimeout,
  );

  it(
    '«Column» без «Document» — теж 0 запитів',
    async () => {
      // ✎ audit-filters-live D3: «Column» - a choice, not a number; a column without a document arrives via the URL.
      const seen = count();
      show('/admin/audit?columnDefId=11');

      await screen.findByRole('textbox', { name: '⟦audit.columnDefId⟧' }, { timeout: SlowEnvTimeout });
      await waitFor(() => expect(seen).toHaveLength(1));
      await settle();

      expect(seen).toHaveLength(1);
      expect(seen[0]?.has('columnDefId')).toBe(false);
      expect(activeHint()?.textContent).toBe('⟦audit.cellHint⟧');
    },
    SlowEnvTimeout,
  );

  it(
    'далі «Document» — рівно 1 запит, і вже з набраним ключем рядка; причина зникає',
    async () => {
      const seen = count();
      const user = userEvent.setup();
      show('/admin/audit?rowKey=R12345');

      const documentField = await screen.findByRole('textbox', { name: '⟦audit.document⟧' }, { timeout: SlowEnvTimeout });
      await waitFor(() => expect(seen).toHaveLength(1));
      expect(seen[0]?.has('rowKey')).toBe(false);

      // ✎ audit-filters-live D2: the document code searches, the document is chosen by a list item.
      await user.type(documentField, 'DOC-7');
      await user.click(await screen.findByRole('option', { name: 'DOC-7' }, { timeout: SlowEnvTimeout }));
      await waitFor(() => expect(seen).toHaveLength(2));
      await settle();

      expect(seen).toHaveLength(2);
      expect(seen[1]?.get('documentId')).toBe('7');
      expect(seen[1]?.get('rowKey')).toBe('R12345');
      expect(activeHint()).toBeNull();
    },
    SlowEnvTimeout,
  );
});

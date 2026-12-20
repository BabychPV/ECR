import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { JSX } from 'react';
import { AuditPage } from '@/pages/admin/AuditPage';
import { ConsistencyIssuesPage } from '@/pages/admin/ConsistencyIssuesPage';
import { FilterDebounceMs } from '@/shared/ui/useDebouncedFilter';
import { t } from '@/shared/i18n';
import { testTheme } from '@/test/render';

/**
 * Changing the filter AFTER paging with "More" — exactly one request.
 *
 * ⛔ Before the fix the cursor was reset from the RAW field value (`setCursor(null)`
 * in `onChange`), while the filter was applied from the deferred one. The very first keystroke
 * produced a request "old filter, first page", and only after a pause a request
 * with the new filter: two requests for one input.
 *
 * ⛔ Mutation proof (✎ W-3): put the RAW field value instead of the applied one into the `useInfiniteQuery` key (`journalPages.ts` / `ConsistencyIssuesPage`) —
 * an extra "old filter" request appears before the pause; remove the filter
 * from the key — the request with the new filter does not go at all (the tests go red).
 */

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const SlowEnvTimeout = 400_000;

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

const structureRow = {
  changedAt: '2026-01-05T10:00:00Z',
  changedByUserId: 41,
  entityType: 'cfg.Template',
  entityId: 3,
  operation: 'Update',
  changeReason: null,
};

const issueRow = {
  id: 1,
  ruleCode: 'CNS-01',
  entityType: 'cfg.Template',
  entityId: 3,
  message: 'broken',
  detectedAt: '2026-01-05T10:00:00Z',
  resolvedAt: null,
};

/**
 * Every request to `path`; the first page (without a cursor) returns `nextCursor`,
 * so the "More" button appears.
 */
function serve(path: string, row: unknown): URLSearchParams[] {
  const seen: URLSearchParams[] = [];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = new URL(String(input), 'http://x');

      if (url.pathname === '/api/v1/me') return json({ permissions: [], denies: [], grants: {} });
      if (url.pathname.endsWith('/entity-types')) return json(['cfg.Template']);
      if (url.pathname === path) {
        seen.push(url.searchParams);
        const cursor = url.searchParams.get('cursor');

        return json({ items: [row], nextCursor: cursor === null ? 'page-2' : null, totalCount: null });
      }

      return json({ items: [], nextCursor: null, totalCount: 0 });
    }),
  );

  return seen;
}

function show(page: JSX.Element, path: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={[path]}>
        <QueryClientProvider client={client}>{page}</QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

const settle = (): Promise<void> => new Promise((resolve) => setTimeout(resolve, FilterDebounceMs * 2));

/** Pages to the second page, picks the `option` variant in the `label` list and returns the requests AFTER paging. */
async function pageThenSelect(seen: URLSearchParams[], label: string, option: string): Promise<URLSearchParams[]> {
  const user = userEvent.setup();
  const more = await screen.findByRole('button', { name: t('documents.more') }, { timeout: SlowEnvTimeout });

  await user.click(more);
  await waitFor(() => expect(seen).toHaveLength(2));
  expect(seen[1]?.get('cursor')).toBe('page-2');

  await user.click(screen.getByLabelText(label));
  await user.click(await screen.findByRole('option', { name: option }));
  await waitFor(() => expect(seen.length).toBeGreaterThan(2));
  await settle();

  return seen.slice(2);
}

describe('скидання курсора разом із відкладеним фільтром', () => {
  // ✎ `R-18`: "By user" became a pick by name (`Select`) — an input that has to be
  // deferred no longer exists for it; the cursor reset is guarded by the fields below.

  it(
    '/admin/audit?view=structure: «Entity type» після «More» — один запит',
    async () => {
      const seen = serve('/api/v1/audit/structure', structureRow);
      show(<AuditPage />, '/admin/audit?view=structure');

      // ✎ P-1124-4: "Entity type" is a pick (type code), not an input; the cursor reset is the same.
      const user = userEvent.setup();
      const more = await screen.findByRole('button', { name: t('documents.more') }, { timeout: SlowEnvTimeout });
      await user.click(more);
      await waitFor(() => expect(seen).toHaveLength(2));
      expect(seen[1]?.get('cursor')).toBe('page-2');

      await user.click(screen.getByRole('textbox', { name: '⟦audit.entityType⟧' }));
      await user.click(await screen.findByRole('option', { name: 'Template' }, { timeout: SlowEnvTimeout }));
      await waitFor(() => expect(seen.length).toBeGreaterThan(2));
      await settle();

      expect(seen.slice(2).map((query) => [query.get('entityType'), query.get('cursor')])).toEqual([['cfg.Template', null]]);
    },
    SlowEnvTimeout,
  );

  it(
    '/admin/consistency: «Rule» після «More» — один запит',
    async () => {
      const seen = serve('/api/v1/consistency/issues', issueRow);
      show(<ConsistencyIssuesPage />, '/admin/consistency');

      // ✎ 24.11: "Rule" is a list of known rules (select), not an input field; same behavior — changing the filter after
      // "More" gives exactly one request with the new rule and WITHOUT a cursor (first page).
      const after = await pageThenSelect(seen, '⟦consistency.rule⟧', '⟦consistency.rule.BROKEN_FK⟧');

      expect(after.map((query) => [query.get('ruleCode'), query.get('cursor')])).toEqual([['BROKEN_FK', null]]);
    },
    SlowEnvTimeout,
  );
});

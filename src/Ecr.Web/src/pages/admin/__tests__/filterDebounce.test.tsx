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
import { testTheme } from '@/test/render';

/**
 * Text/numeric filters: one input — one request.
 *
 * ⛔ Live stand (2026-09-24): typing `R12345` in "Row key" on `/admin/audit`
 * produced six `GET /api/v1/audit/cells?…&rowKey=R`, `R1`, … `R12345` — against a
 * partitioned log. The subject of the check is the COUNTER of requests with the
 * filter parameter, not the look of the field.
 *
 * ⛔ Mutation proof: in `useDebouncedFilter` return `value` instead of
 * `debounced` — each test below sees a request for EVERY keystroke
 * (`['R', 'R1', …]`) and goes red.
 */

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const SlowEnvTimeout = 400_000;

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

const me = {
  denies: [],
  grants: {},
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: [],
  simulatedForUserId: null,
  userId: 1,
  userName: 'tester',
};

/** The value of `param` in each request to `path` (an empty string — no parameter). */
function count(path: string, param: string): string[] {
  const seen: string[] = [];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = new URL(String(input), 'http://x');

      if (url.pathname === path) seen.push(url.searchParams.get(param) ?? '');
      if (url.pathname === '/api/v1/me') return json(me);
      if (url.pathname === '/api/v1/audit/structure/entity-types') return json(['cfg.Template']);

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

/** Waits until the pause has passed with a margin, so that "only one request" is not a timing coincidence. */
const settle = (): Promise<void> => new Promise((resolve) => setTimeout(resolve, FilterDebounceMs * 2));

/** Types `text` into the field and checks: the field updated immediately, the network got exactly one request. */
async function typeAndCount(label: string, text: string, seen: string[]): Promise<void> {
  const user = userEvent.setup();
  const input = await screen.findByRole('textbox', { name: label }, { timeout: SlowEnvTimeout });

  // Opening the page — one request without a filter.
  await waitFor(() => expect(seen).toEqual(['']));

  await user.type(input, text);
  // The value in the field — immediately, without a pause.
  expect((input as HTMLInputElement).value).toBe(text);

  await waitFor(() => expect(seen).toEqual(['', text]));
  await settle();
  expect(seen).toEqual(['', text]);
}

describe('/admin/audit — журнал змін комірок', () => {
  it(
    '«Row key»: набір R12345 — один запит, а не шість',
    async () => {
      const seen = count('/api/v1/audit/cells', 'rowKey');
      // ⚠ With a document: without it the row key does not go into the request at all
      // (`AuditPage.cellNeedsDocument.test.tsx`).
      show(<AuditPage />, '/admin/audit?documentId=7');

      await typeAndCount('⟦audit.rowKey⟧', 'R12345', seen);
    },
    SlowEnvTimeout,
  );

  // ✎ `R-18`: "By user" is no longer a field for typing a number, but a pick by name
  // (`Select`): one pick — one request, nothing to defer.

  it(
    // ✎ audit-filters-live D2: "Document" — document search by name/code; typing 12345 — one search request.
    '«Document» (пошук): набір 12345 — один запит пошуку',
    async () => {
      const seen = count('/api/v1/documents', 'q');
      show(<AuditPage />, '/admin/audit');

      await typeAndCount('⟦audit.document⟧', '12345', seen);
    },
    SlowEnvTimeout,
  );

  it(
    // ✎ audit-filters-live D3: "Column" — a pick by label; the typed text does not go into the log as a number.
    '«Column» (вибір): набір 12345 — жодного запиту з columnDefId',
    async () => {
      const seen = count('/api/v1/audit/cells', 'columnDefId');
      show(<AuditPage />, '/admin/audit?documentId=7');

      const user = userEvent.setup();
      const input = await screen.findByRole('textbox', { name: '⟦audit.columnDefId⟧' }, { timeout: SlowEnvTimeout });
      await waitFor(() => expect(seen).toEqual(['']));
      await user.type(input, '12345');
      await settle();
      expect(seen).toEqual(['']);
    },
    SlowEnvTimeout,
  );
});

describe('/admin/audit?view=structure — журнал структурних змін', () => {
  // ✎ P-1124-4: "Entity type" — a pick from the window types (`/structure/entity-types`), not a code input: one pick —
  // one request with the type CODE (the server looks for an exact match).
  it(
    '«Entity type»: вибір Template — один запит із кодом',
    async () => {
      const seen = count('/api/v1/audit/structure', 'entityType');
      show(<AuditPage />, '/admin/audit?view=structure');

      const user = userEvent.setup();
      const input = await screen.findByRole('textbox', { name: '⟦audit.entityType⟧' }, { timeout: SlowEnvTimeout });
      await waitFor(() => expect(seen).toEqual(['']));

      await user.click(input);
      await user.click(await screen.findByRole('option', { name: 'Template' }, { timeout: SlowEnvTimeout }));

      await waitFor(() => expect(seen).toEqual(['', 'cfg.Template']));
      await settle();
      expect(seen).toEqual(['', 'cfg.Template']);
    },
    SlowEnvTimeout,
  );
});

describe('/admin/consistency — перелік розбіжностей', () => {
  it(
    '«Rule»: вибір правила — один запит',
    async () => {
      const seen = count('/api/v1/consistency/issues', 'ruleCode');
      show(<ConsistencyIssuesPage />, '/admin/consistency');

      // ✎ 24.11: "Rule" — a list of known rules (select), no per-character input; the guarded behavior is the same — one
      // filter change gives exactly one request with it, not a request per intermediate state.
      const user = userEvent.setup();
      const field = await screen.findByLabelText('⟦consistency.rule⟧', undefined, { timeout: SlowEnvTimeout });
      await waitFor(() => expect(seen).toEqual(['']));

      await user.click(field);
      await user.click(await screen.findByRole('option', { name: '⟦consistency.rule.BROKEN_FK⟧' }));

      await waitFor(() => expect(seen).toEqual(['', 'BROKEN_FK']));
      await settle();
      expect(seen).toEqual(['', 'BROKEN_FK']);
    },
    SlowEnvTimeout,
  );
});

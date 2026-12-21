import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, useLocation } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { JSX } from 'react';
import { AuditPage } from '@/pages/admin/AuditPage';
import { parseAuthorParam } from '@/features/audit/authorOptions';
import { cellChangesQuery } from '@/features/audit/api';
import { testTheme } from '@/test/render';

/**
 * fx-admin-polish-2 AC-3 (C-10): the Audit screen URL holds the author key, not the `UserId` number (`?author=9`).
 */
const SlowEnvTimeout = 120_000;
const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const requests: string[] = [];

function serve(): void {
  requests.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = new URL(String(input), 'http://x');
      if (url.pathname === '/api/v1/me') {
        return json({ userId: 1, userName: 'a', language: 'en', permissions: ['Security.ViewAudit'] });
      }
      if (url.pathname === '/api/v1/audit/authors') {
        return json([{ userId: 9, displayName: 'Ann', login: null, key: 'a-0123456789ab' }]);
      }
      if (url.pathname === '/api/v1/documents') return json({ items: [], nextCursor: null });
      if (url.pathname === '/api/v1/audit/cells') {
        requests.push(url.search);
        return json({ items: [], nextCursor: null, totalCount: 0 });
      }
      return json(null);
    }),
  );
}

let location = '';
function Where(): JSX.Element | null {
  location = useLocation().search;
  return null;
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function mount(entry: string): void {
  render(
    <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
      <MantineProvider theme={testTheme}>
        <MemoryRouter initialEntries={[entry]}>
          <AuditPage />
          <Where />
        </MemoryRouter>
      </MantineProvider>
    </QueryClientProvider>,
  );
}

describe('AuditPage: автор в адресі — ключ, не номер', () => {
  it(
    'вибір автора кладе в адресу ключ, а запит несе authorKey',
    async () => {
      serve();
      mount('/admin/audit?from=2026-11-18&to=2026-11-25');
      const user = userEvent.setup();

      const field = await screen.findByRole('textbox', { name: '⟦audit.author⟧' });
      await user.click(field);
      await user.click(await screen.findByRole('option', { name: 'Ann' }));

      await waitFor(() => expect(location).toContain('author=a-0123456789ab'));
      expect(location).not.toContain('author=9');
      await waitFor(() => expect(requests.some((r) => r.includes('authorKey=a-0123456789ab'))).toBe(true));
      expect(requests.some((r) => /[?&]author=9(&|$)/.test(r))).toBe(false);
    },
    SlowEnvTimeout,
  );

  it(
    'старий адрес ?author=9 ще працює: номер іде в запит як author',
    async () => {
      serve();
      mount('/admin/audit?from=2026-11-18&to=2026-11-25&author=9');
      await waitFor(() => expect(requests.some((r) => /[?&]author=9(&|$)/.test(r))).toBe(true));
    },
    SlowEnvTimeout,
  );
});

describe('parseAuthorParam / cellChangesQuery', () => {
  it('число — старий номер, решта — ключ', () => {
    expect(parseAuthorParam(null)).toEqual({ id: null, key: null });
    expect(parseAuthorParam('9')).toEqual({ id: 9, key: null });
    expect(parseAuthorParam('-1')).toEqual({ id: -1, key: null });
    expect(parseAuthorParam('a-0123456789ab')).toEqual({ id: null, key: 'a-0123456789ab' });
    expect(cellChangesQuery({ from: '2026-11-18', to: '2026-11-25', authorKey: 'system' })).toContain('authorKey=system');
  });
});

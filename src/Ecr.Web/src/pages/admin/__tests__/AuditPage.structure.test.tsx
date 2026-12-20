import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { AuditPage } from '@/pages/admin/AuditPage';
import { structureChangesQuery } from '@/features/audit/api';
import { testTheme } from '@/test/render';

/**
 * `BE-16`: the structure changes tab asks for ITS OWN route with the page window.
 *
 * ⛔ The subject is the request address, as in `AuditPage.filters.test.tsx`: a tab that is
 * drawn and asks for the wrong thing (or asks for nothing) looks like «there were no changes».
 */
const page = {
  items: [
    {
      changedAt: '2026-01-05T10:00:00Z',
      changedByUserId: 41,
      changeReason: null,
      entityId: 3,
      entityType: 'cfg.RegistryDef',
      newJson: null,
      oldJson: null,
      operation: 'SaveRules',
    },
  ],
  nextCursor: null,
  totalCount: null,
};

/** All audit addresses the client actually requested. */
function mockFetch(): string[] {
  const seen: string[] = [];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/audit/')) {
        seen.push(url);
      }

      return new Response(JSON.stringify(url.includes('/api/v1/audit/') ? page : null), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );

  return seen;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

const SlowEnvTimeout = 400_000;

describe('structureChangesQuery', () => {
  it('несе вікно завжди, фільтри — лише коли задано', () => {
    const bare = new URLSearchParams(structureChangesQuery({ from: '2026-01-01', to: '2026-01-08' }));
    expect([...bare.keys()].sort()).toStrictEqual(['from', 'limit', 'to']);

    const full = new URLSearchParams(
      structureChangesQuery({
        from: '2026-01-01',
        to: '2026-01-08',
        entityType: 'cfg.RegistryDef',
        changedByUserId: 41,
        cursor: 'abc',
      }),
    );
    expect(full.get('entityType')).toBe('cfg.RegistryDef');
    expect(full.get('changedByUserId')).toBe('41');
    expect(full.get('cursor')).toBe('abc');
  });
});

describe('AuditPage: вкладка структурних змін', () => {
  it(
    'питає /audit/structure з вікном сторінки і НЕ питає журнал комірок',
    async () => {
      const seen = mockFetch();
      const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

      render(
        <MantineProvider theme={testTheme}>
          <MemoryRouter
            initialEntries={[
              '/admin/audit?view=structure&from=2026-01-01&to=2026-01-08&entityType=cfg.RegistryDef&changedBy=41',
            ]}
          >
            <QueryClientProvider client={client}>
              <AuditPage />
            </QueryClientProvider>
          </MemoryRouter>
        </MantineProvider>,
      );

      await screen.findByText('Save rules', {}, { timeout: SlowEnvTimeout });

      // ⛔ Mutation: remove `!structure` from `useCellChangePages(applied, !structure)`
      // - a second request appears here, over the `aud.CellChange` partitions, for the sake of
      // a table that is not visible on the tab.
      // ✎ P-1124-4: «Entity type» options (`/structure/entity-types`) - a separate light request; log requests - exactly one.
      const journals = seen.filter((url) => !url.includes('/entity-types') && !url.includes('/audit/authors'));
      expect(journals).toHaveLength(1);
      expect(journals[0]).toContain('/api/v1/audit/structure?');

      const query = new URLSearchParams(journals[0]!.split('?')[1]);
      expect(query.get('from')).toBe(new Date(2026, 0, 1).toISOString());
      // ⚠ `U-20`: the end of the window is midnight of the NEXT day: the named day is in the window.
      expect(query.get('to')).toBe(new Date(2026, 0, 9).toISOString());
      expect(query.get('entityType')).toBe('cfg.RegistryDef');
      expect(query.get('changedByUserId')).toBe('41');
    },
    SlowEnvTimeout,
  );
});

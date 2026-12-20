import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { AuditPage } from '@/pages/admin/AuditPage';
import { securityEventsQuery } from '@/features/audit/api';
import { testTheme } from '@/test/render';

/**
 * FR-5.24: the security events tab asks for ITS OWN route `/audit/security` with the page window and shows
 * an access denial (`AccessDenied`) - a log reader that did not exist before.
 *
 * ⛔ The subject is the request address (as in `AuditPage.structure.test.tsx`): a tab that is drawn but asks
 * for the wrong thing looks like «there were no events».
 */
const page = {
  items: [
    {
      changedAt: '2026-01-05T10:00:00Z',
      eventType: 'AccessDenied',
      targetUserId: null,
      targetRoleId: null,
      detailsJson: '{"code":"ECR-AUTH-0403","method":"GET","route":"api/v1/audit/security"}',
      changedByUserId: 41,
      changedByDisplayName: 'Intruder',
      correlationId: 'corr-123',
    },
  ],
  nextCursor: null,
  totalCount: null,
};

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

describe('securityEventsQuery', () => {
  it('несе вікно завжди, фільтри — лише коли задано', () => {
    const bare = new URLSearchParams(securityEventsQuery({ from: '2026-01-01', to: '2026-01-08' }));
    expect([...bare.keys()].sort()).toStrictEqual(['from', 'limit', 'to']);

    const full = new URLSearchParams(
      securityEventsQuery({
        from: '2026-01-01',
        to: '2026-01-08',
        eventType: 'AccessDenied',
        changedByUserId: 41,
        cursor: 'abc',
      }),
    );
    expect(full.get('eventType')).toBe('AccessDenied');
    expect(full.get('changedByUserId')).toBe('41');
    expect(full.get('cursor')).toBe('abc');
  });
});

describe('AuditPage: вкладка подій безпеки', () => {
  it(
    'питає /audit/security з вікном сторінки, показує подію й НЕ питає журнал комірок',
    async () => {
      const seen = mockFetch();
      const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

      render(
        <MantineProvider theme={testTheme}>
          <MemoryRouter
            initialEntries={['/admin/audit?view=security&from=2026-01-01&to=2026-01-08&eventType=AccessDenied&changedBy=41']}
          >
            <QueryClientProvider client={client}>
              <AuditPage />
            </QueryClientProvider>
          </MemoryRouter>
        </MantineProvider>,
      );

      await screen.findByText('corr-123', {}, { timeout: SlowEnvTimeout });
      expect(screen.getAllByText('Access denied').length).toBeGreaterThan(0);
      expect(screen.getByText('Intruder')).toBeTruthy();
      // ✎ debt-1109 x10: «Details» - readable pairs, not raw JSON (mutation: show `detailsJson` - red).
      expect([...document.querySelectorAll('[data-audit-detail-row]')].map((row) => row.textContent)).toStrictEqual([
        'Code: ECR-AUTH-0403',
        'Method: GET',
        'Route: api/v1/audit/security',
      ]);

      // ⛔ Mutation: in `AuditPage` replace `!other` with `!structure` in `useCellChangePages(applied, !other)` -
      // a second request appears (over the `aud.CellChange` partitions) for the sake of an invisible table.
      // ✎ P-1124-4: event type filter options (`/audit/security/event-types`) - a separate light request; log requests - exactly one.
      const journals = seen.filter((url) => !url.includes('/event-types') && !url.includes('/audit/authors'));
      expect(journals).toHaveLength(1);
      expect(journals[0]).toContain('/api/v1/audit/security?');
      expect(seen.some((url) => url.includes('/api/v1/audit/security/event-types?'))).toBe(true);

      const query = new URLSearchParams(journals[0]!.split('?')[1]);
      expect(query.get('from')).toBe(new Date(2026, 0, 1).toISOString());
      expect(query.get('to')).toBe(new Date(2026, 0, 9).toISOString());
      expect(query.get('eventType')).toBe('AccessDenied');
      expect(query.get('changedByUserId')).toBe('41');
    },
    SlowEnvTimeout,
  );
});

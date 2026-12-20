import { describe, it, expect, vi, afterEach } from 'vitest';
import { configure, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { AuditPage } from '@/pages/admin/AuditPage';
import { testTheme } from '@/test/render';

configure({ asyncUtilTimeout: 20_000 });

/**
 * `R-18`, typing delay in the log filter (live 72–117 ms): every
 * applied debounce put a skeleton in place of the table and rebuilt it anew.
 * Now the previous page stays while the new one is on the way.
 */

const row = {
  changedAt: '2026-09-24T10:00:00Z', periodKey: 202609, documentId: 1, rowKey: 'R1', columnDefId: 2,
  oldValue: '1', newValue: '2', changedByUserId: 3, origin: 'UserEdit', isLateEdit: false,
  changedByDisplayName: 'D. Nurlanova', documentBusinessKey: 'AKT-001', columnCode: 'CO2', columnDataType: 'Decimal',
};

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('AuditPage: зміна фільтра не прибирає таблицю', { timeout: 60_000 }, () => {
  it('поки їде нова сторінка — на екрані попередня, а не скелет', async () => {
    let release: (() => void) | null = null;

    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        const json = (body: unknown): Response =>
          new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

        if (url.includes('/api/v1/me')) {
          return json({ userId: 1, userName: 'a', language: 'en', permissions: [], grants: {}, denies: [], isSimulation: false, simulatedForUserId: null, mustChangePassword: false });
        }

        if (url.includes('/api/v1/audit/cells') && url.includes('lateOnly=true')) {
          // The second page is «in flight» until the test releases it.
          await new Promise<void>((resolve) => {
            release = resolve;
          });
        }

        return json({ items: [row], nextCursor: null, totalCount: null });
      }),
    );

    render(
      <MantineProvider theme={testTheme}>
        <MemoryRouter initialEntries={['/admin/audit']}>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <AuditPage />
          </QueryClientProvider>
        </MemoryRouter>
      </MantineProvider>,
    );

    expect(await screen.findByText('AKT-001')).toBeTruthy();

    // ✎ audit-filters-live D2: «Document» is a choice from a list, so the filter change is given by the «Late edits only» checkbox.
    fireEvent.click(screen.getByRole('checkbox', { name: /audit\.lateOnly/ }));

    // The applied filter reached the request…
    await waitFor(() => expect(release).not.toBeNull());

    // ⛔ …and the table is in place. The mutation «`data={changes.data}`» (without
    // `useLastData`) gives a skeleton here and no rows.
    expect(screen.getByText('AKT-001')).toBeTruthy();

    (release as unknown as () => void)();
  });
});

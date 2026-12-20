import { describe, it, expect, vi, afterEach } from 'vitest';
import { configure, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { AuditPage } from '@/pages/admin/AuditPage';
import { archiveWindow } from '@/features/audit/api';
import { testTheme } from '@/test/render';

configure({ asyncUtilTimeout: 20_000 });

/**
 * NF-8.9.6 / D-247: the cell change log also reads the audit archive; a person needs a way to get into a
 * period beyond the «hot» log boundary. The «Archive» button sets a 90-day window before this boundary, and
 * a row from the archive is shown with a mark.
 */

const Hot = {
  changedAt: '2026-09-24T10:00:00Z',
  periodKey: 202609,
  documentId: 1,
  rowKey: 'R1',
  columnDefId: 2,
  oldValue: '1',
  newValue: '2',
  changedByUserId: 3,
  origin: 'UserEdit',
  isLateEdit: false,
  isOutOfWindow: false,
  fromArchive: false,
  isOverwrite: false,
  changedByDisplayName: 'D. Nurlanova',
  documentBusinessKey: 'AKT-001',
  documentNameL10n: null,
  columnCode: 'CO2',
  columnHeaderL10n: { values: { en: 'CO2 emissions' } },
  columnDataType: 'Decimal',
};

const Archived = {
  ...Hot,
  changedAt: '2024-08-10T10:00:00Z',
  periodKey: 202408,
  rowKey: 'R-ARC',
  fromArchive: true,
};

/** Start of the «Archive» window as a request instant: midnight of the named date in the browser time zone. */
function windowStartInstant(): string {
  const [y, m, d] = archiveWindow().from.split('-').map(Number) as [number, number, number];

  return new Date(y, m - 1, d).toISOString();
}

function mockFetch(urls: string[]): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      urls.push(url);

      const archiveWindowUrl = url.includes('/api/v1/audit/cells') && url.includes(encodeURIComponent(windowStartInstant()));
      const body = url.includes('/api/v1/me')
        ? { userId: 1, userName: 'auditor', language: 'en', permissions: ['Security.ViewAudit'], grants: {}, denies: [], isSimulation: false, simulatedForUserId: null, mustChangePassword: false }
        : { items: archiveWindowUrl ? [Archived] : [Hot], nextCursor: null, totalCount: null };

      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
}

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={['/admin/audit']}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <AuditPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('AuditPage: архів аудиту (НФ-8.9.6)', { timeout: 60_000 }, () => {
  it('кнопка «Archive» ставить вікно перед межею гарячого журналу й показує рядок із позначкою', async () => {
    const urls: string[] = [];
    mockFetch(urls);
    show();

    // Initially - the hot window (the last week), the row without a mark.
    const hotRow = (await screen.findByText('R1 · CO2 emissions (CO2)')).closest('tr') as HTMLElement;
    expect(hotRow.querySelector('[data-audit-archive]')).toBeNull();

    // ✎ AC-3 (C-10): «show archive» is not in the filter row (it was read there as a destructive action), but a separate row; it does
    // not archive or delete anything, so there is no confirmation dialog. Mutation: put the button back into `FilterRow` - red.
    const archiveButton = screen.getByText('⟦audit.archiveWindow⟧');
    expect(archiveButton.closest('[data-audit-filter-row]')).toBeNull();
    expect(archiveButton.closest('[data-audit-archive-row]')).not.toBeNull();
    fireEvent.click(archiveButton);
    expect(screen.queryByRole('dialog')).toBeNull();

    // The request went exactly for the «90 days before the boundary» window: midnight of `from` and midnight of the day after `to` in the browser time zone.
    const { to } = archiveWindow();
    const [ty, tm, td] = to.split('-').map(Number) as [number, number, number];
    const expectedFrom = windowStartInstant();
    const expectedTo = new Date(ty, tm - 1, td + 1).toISOString();

    await waitFor(() => {
      const cells = urls.filter((u) => u.includes('/api/v1/audit/cells'));
      const last = new URL(cells[cells.length - 1] as string, 'http://localhost');
      expect(last.searchParams.get('from')).toBe(expectedFrom);
      expect(last.searchParams.get('to')).toBe(expectedTo);
    });

    // A row from the archive - with a mark; the mutation «remove fromArchive in CellChangesTable» leaves it without one.
    const archivedRow = (await screen.findByText('R-ARC · CO2 emissions (CO2)')).closest('tr') as HTMLElement;
    expect(archivedRow.querySelector('[data-audit-archive]')).not.toBeNull();
  });
});

import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, useLocation } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { CampaignOverviewPage } from '@/pages/admin/CampaignOverviewPage';

/**
 * `CampaignOverviewPage`: a bare `NumberInput` (label `documents.period`,
 * number `202609` with no format explanation) replaced with `PeriodPicker` -
 * the same anti-pattern that was already fixed in `DocumentsPage`/`DocumentPage`
 * (UI-06, `docs/build/DIRECTIVE-15-FRONTEND.md:129`).
 *
 * ⛔ Mutation proof (R-A6, the same one already proven for `DocumentsPage`):
 * a click «forward» on December must give JANUARY OF THE NEXT YEAR, not
 * `periodKey + 1` (an invalid `…13`). If the page copied `shiftPeriod`
 * instead of taking the verified `PeriodPicker`, exactly this line
 * would go red on the smallest divergence of the copy from the original.
 *
 * ⚠ The `null` semantics here are «clearing returns the effective period to
 * the default»: `setPeriodKey(null)` removes `periodKey` from the URL, and
 * `urlPeriod ?? currentPeriodKey()` in the component itself substitutes the current
 * month - just like the replaced `NumberInput` did
 * (`typeof value === 'number' ? value : null`).
 */

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) {
        return new Response(
          JSON.stringify({
            denies: [],
            grants: {},
            isSimulation: false,
            language: 'en',
            mustChangePassword: false,
            permissions: ['Report.ViewCampaign'],
            simulatedForUserId: null,
            userId: 1,
            userName: 'tester',
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      if (url.includes('/api/v1/campaign/documents')) {
        return new Response(JSON.stringify({ items: [], projects: [], totals: { documents: 0 }, nextCursor: null }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      return new Response(JSON.stringify(null), { status: 200 });
    }),
  );
}

let seenSearch = '';
function LocationSpy(): null {
  seenSearch = useLocation().search;
  return null;
}

function show(initialPath: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <MemoryRouter initialEntries={[initialPath]}>
        <LocationSpy />
        <QueryClientProvider client={client}>
          <CampaignOverviewPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  seenSearch = '';
});

describe('CampaignOverviewPage: PeriodPicker замість NumberInput', () => {
  it(
    'грудень → «вперед» → січень НАСТУПНОГО року (не 202613), календарем, не periodKey+1',
    async () => {
      mockFetch();
      show('/admin/campaign?periodKey=202612');

      const next = await screen.findByRole('button', { name: '⟦period.next⟧' });
      fireEvent.click(next);

      await waitFor(() => expect(seenSearch).toBe('?periodKey=202701'));
    },
  );

  it('очищення поля прибирає periodKey з адреси (та сама поведінка, що й у старого NumberInput)', async () => {
    mockFetch();
    show('/admin/campaign?periodKey=202512');

    const input = await screen.findByLabelText('⟦documents.period⟧');
    fireEvent.change(input, { target: { value: '' } });

    await waitFor(() => expect(seenSearch).not.toContain('periodKey'));
  });
});

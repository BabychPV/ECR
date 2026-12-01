import type { JSX, ReactNode } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { useYearUnmatchedRows } from '@/features/documents/useUnmatchedRows';

/**
 * speed-first-open (P-1201-LIMITS): запит року проблем (`calculation-issues?year=true`, ≈ 4 с на сервері) не стартує,
 * доки сторінка не дозволила другу чергу читань (`fetchNow`, перший зріз таблиці прийшов); `pending` лишається `true` —
 * панель не каже «проблем немає», поки відповідь ще не просили.
 */
const Anchor = 209901;

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('useYearUnmatchedRows — запит року й `fetchNow`', () => {
  it('fetchNow=false: запиту `year=true` немає, `pending` true; fetchNow=true: рівно один запит', async () => {
    const fetchMock = vi.fn(async () => json({ items: [], formulaErrors: null }));
    vi.stubGlobal('fetch', fetchMock);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const wrapper = ({ children }: { children: ReactNode }): JSX.Element => (
      <QueryClientProvider client={client}>{children}</QueryClientProvider>
    );

    const { result, rerender } = renderHook(
      ({ now }: { now: boolean }) => useYearUnmatchedRows(1, Anchor, null, true, null, [], now),
      { wrapper, initialProps: { now: false } },
    );
    await new Promise((resolve) => setTimeout(resolve, 30));
    expect(fetchMock).not.toHaveBeenCalled();
    expect(result.current.pending).toBe(true);

    rerender({ now: true });
    await waitFor(() => expect(result.current.pending).toBe(false));
    const urls = fetchMock.mock.calls.map((call) => String((call as unknown[])[0]));
    expect(urls.filter((u) => u.includes('year=true'))).toHaveLength(1);
  });
});

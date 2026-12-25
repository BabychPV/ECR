import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/*
 * ⛔ The address is written in full next to `apiFetch` — the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks for exactly the `/api/v1/…` literal.
 */

/** One palette data search match (BE-19). The client builds the route from `kind`. */
export type SearchHit = components['schemas']['SearchHitDto'];

/** The same minimum as on the server: a shorter query does not go to the network at all. */
export const searchMinLength = 2;

/**
 * Documents, templates and registries by a substring of code or name — only those visible
 * to the user (rights and grants are checked by the server).
 */
export function searchData(query: string, limit?: number): Promise<SearchHit[]> {
  const term = query.trim();
  if (term.length < searchMinLength) {
    return Promise.resolve([]);
  }

  const params = new URLSearchParams({ q: term });
  if (limit !== undefined) {
    params.set('limit', String(limit));
  }

  return apiFetch<SearchHit[]>(`/api/v1/search?${params.toString()}`);
}

/** How many matches the palette shows. */
export const SearchShown = 10;

/** Hook for the palette: disabled while the query is shorter than the minimum. */
export function useDataSearch(query: string): UseQueryResult<SearchHit[]> {
  const term = query.trim();

  return useQuery({
    queryKey: ['search', term],
    // One more than is shown proves that there are others.
    queryFn: () => searchData(term, SearchShown + 1),
    enabled: term.length >= searchMinLength,
    staleTime: 30_000,
    // Returning to the window while waiting after a 429 would re-request the frozen key.
    refetchOnWindowFocus: false,
  });
}

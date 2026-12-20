import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * ✎ b27: years for the "Year" filter of the document list — in one request (`GET /documents/years`, only visible projects), without a calendar
 * of each project. A separate file, not `documents/api.ts`: that one is shared with the DocumentPage route, which is near the 250 KB limit.
 */
export function listDocumentYears(): Promise<number[]> {
  return apiFetch<components['schemas']['DocumentYearsResponse']>('/api/v1/documents/years').then((response) => [...response.years]);
}

/** Years from the server + the chosen one (from the address), newest first; while the request is in flight — only the chosen one. */
export function withSelectedYear(years: readonly number[] | undefined, selected: number | null): number[] {
  const all = new Set(years);
  if (selected !== null) all.add(selected);

  return [...all].sort((a, b) => b - a);
}

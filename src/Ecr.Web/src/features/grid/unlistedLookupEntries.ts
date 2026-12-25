import { useEffect, useMemo, useState } from 'react';
import { useQueries, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import type { RegistryEntryDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';

export type RegistryEntryDetailDto = components['schemas']['RegistryEntryDetailDto'];

/**
 * PS-P2 (D-PS-6): a closed registry entry does not reach the as-of-date list
 * (`GET …/entries?asOf=` returns only the current ones), while the cell/header holds its id.
 * Previously the raw id was shown. Here the name is fetched separately — by the same
 * `GET …/entries/{id}` (the contract is unchanged) — and only for ids that are not in
 * the list. The list for SELECTION does not change: closed entries do not
 * appear in it, so they are unavailable for a new choice.
 */

/** Fetch request: the registry and ids that are not in its as-of-date list. */
export interface UnlistedLookupRequest {
  readonly registryId: number;
  readonly code: string;
  readonly ids: readonly number[];
}

/** Names of a registry asked at a time: thousands of distinct ids must not cause a request storm. The next ones go when these are there. */
const IdsAtATime = 200;

const StaleTimeMs = 5 * 60_000;

/**
 * Which ids to fetch: `values` that are numbers but not `entries` records.
 * `entries === undefined` (the list is still loading) — fetch nothing, to avoid asking unnecessarily.
 */
export function unlistedIdsOf(
  values: Iterable<unknown>,
  entries: readonly RegistryEntryDto[] | undefined,
): number[] {
  if (entries === undefined) return [];

  const known = new Set<number>();
  for (const entry of entries) known.add(entry.id);

  const wanted = new Set<number>();
  for (const value of values) {
    const id =
      typeof value === 'number'
        ? value
        : typeof value === 'string' && value.trim().length > 0
          ? Number(value)
          : Number.NaN;
    if (Number.isInteger(id) && id > 0 && !known.has(id)) wanted.add(id);
  }

  return [...wanted].sort((a, b) => a - b);
}

/** Entry label: name + a "closed" mark if the entry has an end of validity. */
export function unlistedEntryLabel(detail: RegistryEntryDetailDto): string {
  const name = localized(detail.displayL10n) || detail.code;

  return detail.validTo === null ? name : t('grid.lookupClosedEntry', { name });
}

/** The entries by registry and id, and which of the asked ones the server does not give. */
export type UnlistedDetails = ReadonlyMap<number, ReadonlyMap<number, RegistryEntryDetailDto>> & {
  readonly refused: readonly { readonly registryId: number; readonly id: number }[];
};

interface Flat {
  readonly registryId: number;
  readonly id: number;
  readonly code: string;
}

/** `null` - the server does not give this entry (deleted, no right); `undefined` - on its way. */
function combineLabels(results: UseQueryResult<RegistryEntryDetailDto>[]): (RegistryEntryDetailDto | null | undefined)[] {
  return results.map((result) => result.data ?? (result.isError ? null : undefined));
}

/**
 * Labels of closed/off-list entries: `registryId → (id → label)`.
 * An entry that is not found or was refused is there in words («Name not available»), never as its raw id; one that is still on its way
 * is absent («…», `lookupCellDisplay`).
 */
export function useUnlistedLookupLabels(
  requests: readonly UnlistedLookupRequest[],
  accessDocumentId: number | null = null,
): ReadonlyMap<number, ReadonlyMap<number, string>> {
  const details = useUnlistedLookupDetails(requests, accessDocumentId);

  return useMemo(() => unlistedLabelsOf(details), [details]);
}

/** Labels from the entries: `registryId → (id → label)`. */
export function unlistedLabelsOf(details: UnlistedDetails): ReadonlyMap<number, ReadonlyMap<number, string>> {
  const byRegistry = new Map<number, Map<number, string>>();
  for (const [registryId, entries] of details) {
    byRegistry.set(registryId, new Map([...entries].map(([id, detail]) => [id, unlistedEntryLabel(detail)])));
  }
  for (const { registryId, id } of details.refused) {
    const names = byRegistry.get(registryId) ?? new Map<number, string>();
    names.set(id, t('grid.nameUnknown'));
    byRegistry.set(registryId, names);
  }

  return byRegistry;
}

/**
 * The entries themselves for closed/off-list values: `registryId → (id → entry)`. ✎ UAT 08.11 (F13-p209 P2-2): the reason
 * of a red row names the value and its validity (`rowAttention.ts`), not just "value is invalid".
 * `accessDocumentId` — the document whose project the permission is taken from (`useLookupTargetsSource`); `null` — the permission is global.
 */
export function useUnlistedLookupDetails(
  requests: readonly UnlistedLookupRequest[],
  accessDocumentId: number | null = null,
): UnlistedDetails {
  const [rounds, setRounds] = useState(1);
  const upTo = rounds * IdsAtATime;
  const flat = useMemo<Flat[]>(
    () =>
      requests.flatMap((request) =>
        request.ids.slice(0, upTo).map((id) => ({ registryId: request.registryId, id, code: request.code })),
      ),
    [requests, upTo],
  );

  const details = useQueries({
    queries: flat.map(({ code, id }) => ({
      queryKey: [...queryKeys.registries.entries(code), 'unlisted', id, ...(accessDocumentId === null ? [] : [accessDocumentId])],
      queryFn: () => {
        const url = `/api/v1/registries/${encodeURIComponent(code)}/entries/${String(id)}`;

        return apiFetch<RegistryEntryDetailDto>(
          accessDocumentId === null ? url : `${url}?accessDocumentId=${String(accessDocumentId)}`,
        );
      },
      staleTime: StaleTimeMs,
      retry: false,
    })),
    combine: combineLabels,
  });

  const goOn = requests.some((request) => request.ids.length > upTo) && !details.includes(undefined);
  useEffect(() => {
    if (goOn) setRounds((now) => now + 1);
  }, [goOn, rounds]);

  return useMemo(() => {
    const byRegistry = new Map<number, Map<number, RegistryEntryDetailDto>>();
    const refused: { registryId: number; id: number }[] = [];
    flat.forEach(({ registryId, id }, index) => {
      const detail = details[index];
      if (detail === undefined) return;
      if (detail === null) {
        refused.push({ registryId, id });

        return;
      }

      let entries = byRegistry.get(registryId);
      if (entries === undefined) {
        entries = new Map();
        byRegistry.set(registryId, entries);
      }
      entries.set(id, detail);
    });

    return Object.assign(byRegistry, { refused });
  }, [flat, details]);
}

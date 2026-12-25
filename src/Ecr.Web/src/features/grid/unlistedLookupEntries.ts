import { useMemo } from 'react';
import { useQueries, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';
import type { RegistryEntryDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';

type RegistryEntryNameDto = components['schemas']['RegistryEntryNameDto'];

/**
 * PS-P2 (D-PS-6): a closed registry entry does not reach the as-of-date list
 * (`GET …/entries?asOf=` returns only the current ones), while the cell/header holds its id.
 * Previously the raw id was shown. Here the name is fetched separately — `GET …/entries/names?ids=` —
 * and only for ids that are not in the list. The list for SELECTION does not change: closed entries do not
 * appear in it, so they are unavailable for a new choice.
 */

/** Fetch request: the registry and ids that are not in its as-of-date list. */
export interface UnlistedLookupRequest {
  readonly registryId: number;
  readonly code: string;
  readonly ids: readonly number[];
}

/** Names in one request: a web server in front takes an address of about 2,000 characters by default. The server itself allows 200. */
const NamesPerRequest = 100;

/** Pause before the one more try. */
const RetryPauseMs = 1_000;

const StaleTimeMs = 5 * 60_000;

interface Waiting {
  readonly id: number;
  readonly resolve: (name: RegistryEntryNameDto | null) => void;
  readonly reject: (reason: unknown) => void;
}

/** Names asked for in this moment, by registry and document. */
const waiting = new Map<string, Waiting[]>();

/**
 * The name of one entry; `null` - the server does not give it. All that is asked for in one moment (the cells of the rows just read, the
 * header) goes in one request, and each name is kept by itself: rows that come later ask only for what is new.
 */
function nameOf(code: string, id: number, accessDocumentId: number | null): Promise<RegistryEntryNameDto | null> {
  const key = JSON.stringify([code, accessDocumentId]);

  return new Promise((resolve, reject) => {
    const together = waiting.get(key);
    if (together !== undefined) {
      together.push({ id, resolve, reject });

      return;
    }

    waiting.set(key, [{ id, resolve, reject }]);
    setTimeout(() => {
      const asked = waiting.get(key) ?? [];
      waiting.delete(key);
      for (let from = 0; from < asked.length; from += NamesPerRequest) {
        void readNames(code, asked.slice(from, from + NamesPerRequest), accessDocumentId);
      }
    }, 0);
  });
}

function isRefusal(error: unknown): boolean {
  const status = (error as { problem?: { status: number } } | null)?.problem?.status;

  return status !== undefined && status >= 400 && status < 500;
}

async function readNames(code: string, asked: readonly Waiting[], accessDocumentId: number | null): Promise<void> {
  const query = asked.map(({ id }) => `ids=${String(id)}`);
  if (accessDocumentId !== null) query.push(`accessDocumentId=${String(accessDocumentId)}`);
  const read = () =>
    apiFetch<RegistryEntryNameDto[]>(`/api/v1/registries/${encodeURIComponent(code)}/entries/names?${query.join('&')}`);
  try {
    // One failure would take the names of a whole screen, so it is tried once more; a refusal (4xx) stays one.
    const names = await read().catch(async (error: unknown) => {
      if (isRefusal(error)) throw error;
      await new Promise((done) => setTimeout(done, RetryPauseMs));

      return read();
    });
    const byId = new Map(names.map((name) => [name.id, name]));
    for (const { id, resolve } of asked) resolve(byId.get(id) ?? null);
  } catch (error) {
    for (const { reject } of asked) reject(error);
  }
}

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
export function unlistedEntryLabel(detail: RegistryEntryNameDto): string {
  const name = localized(detail.displayL10n) || detail.code;

  return detail.validTo === null ? name : t('grid.lookupClosedEntry', { name });
}

/** The entries by registry and id, and which of the asked ones the server does not give. */
export type UnlistedDetails = ReadonlyMap<number, ReadonlyMap<number, RegistryEntryNameDto>> & {
  readonly refused: readonly { readonly registryId: number; readonly id: number }[];
};

/** The name of one entry; `null` - the server does not give it. The same request for the page and for a copy (`paging/copyNames.ts`). */
export function unlistedDetailQuery(code: string, id: number, accessDocumentId: number | null) {
  return {
    queryKey: [...queryKeys.registries.entries(code), 'unlisted', id, ...(accessDocumentId === null ? [] : [accessDocumentId])],
    queryFn: () => nameOf(code, id, accessDocumentId),
    staleTime: StaleTimeMs,
    retry: false as const,
  };
}

interface Flat {
  readonly registryId: number;
  readonly id: number;
  readonly code: string;
}

/** `null` - the server does not give this entry (deleted, no right); `undefined` - on its way. */
function combineLabels(results: UseQueryResult<RegistryEntryNameDto | null>[]): (RegistryEntryNameDto | null | undefined)[] {
  return results.map((result) => (result.data === undefined && result.isError ? null : result.data));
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
  const flat = useMemo<Flat[]>(
    () =>
      requests.flatMap((request) =>
        request.ids.map((id) => ({ registryId: request.registryId, id, code: request.code })),
      ),
    [requests],
  );

  const details = useQueries({
    queries: flat.map(({ code, id }) => unlistedDetailQuery(code, id, accessDocumentId)),
    combine: combineLabels,
  });

  return useMemo(() => {
    const byRegistry = new Map<number, Map<number, RegistryEntryNameDto>>();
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

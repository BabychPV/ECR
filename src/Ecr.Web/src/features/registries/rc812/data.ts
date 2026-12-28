import { useCallback } from 'react';
import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryDefDto, RegistryDefinitionDto, UnitRef } from '@/api/types';
import { getRegistryRows, type RegistryRow } from '@/features/registries/rows/api';
import { unitNameById } from '@/features/units/unitChoice';
import type { ListPart } from '@/shared/ui/listPart';

/**
 * Reads for the registry data editor (`FR-8.12`).
 *
 * ⚠ Cache keys start with `'registries'`: saving a batch resets the whole domain with one
 * `invalidateQueries({ queryKey: queryKeys.registries.all() })`, and the entry list on the registries
 * page (`RegistriesPage`) does not stay stale.
 */

/** Key of the registry row pages. */
export const rowsKey = (code: string, asOf: string | null, q: string, asOfUtc: string | null = null) =>
  ['registries', 'rows', code, asOf ?? '', q, asOfUtc ?? ''] as const;

/**
 * The registry description — the same key and request as in the constructor: the cache is shared.
 *
 * `enabled = false` — do not ask the server about a registry that surely does not exist (the FLERT mirror before the first sync, P3 F13
 * #841): otherwise every page opening left a `404` in the browser console.
 */
export function useRegistryDefinition(code: string, enabled = true) {
  return useQuery({
    queryKey: queryKeys.registries.definition(code),
    queryFn: () => apiFetch<RegistryDefinitionDto>(`/api/v1/registries/${encodeURIComponent(code)}/definition`),
    refetchOnWindowFocus: false,
    enabled,
  });
}

/** The registry list: from it — the `Lookup` target code by `lookupRegistryDefId`. */
export function useRegistryList() {
  return useQuery({
    queryKey: queryKeys.registries.list(),
    queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries'),
  });
}

/** Units for `Unit` fields; the key is the same as in the methodology panels. */
export function useUnits(enabled: boolean) {
  return useQuery({
    queryKey: queryKeys.units.all(),
    queryFn: () => apiFetch<UnitRef[]>('/api/v1/units'),
    enabled,
  });
}

/**
 * What a cell of a registry shows. The server sends the code of a unit as its text; the page names a unit as everywhere (`unitNames`), and falls
 * back to the code while the list is on its way or for a unit that is not in it.
 */
export function useCellText(fields: readonly { readonly dataType: string }[]): (field: { readonly dataType: string } | undefined, value: string | null, text: string) => string {
  const units = useUnits(fields.some((field) => field.dataType === 'Unit')).data;

  return useCallback(
    (field, value, text) => (field?.dataType === 'Unit' && value !== null && units !== undefined ? unitNameById(units, Number(value)) : undefined) ?? text,
    [units],
  );
}

/**
 * Registry rows by pages by cursor.
 *
 * ⛔ There is no background re-read: the grid keeps unsaved edits over these rows, and
 * a re-read on focus return would replace the `version` the edit is bound to —
 * the `entryChanged` conflict would vanish unnoticed.
 */
export function useRegistryRows(code: string, asOf: string | null, q: string, enabled: boolean) {
  return useInfiniteQuery({
    queryKey: rowsKey(code, asOf, q),
    queryFn: ({ pageParam }) =>
      getRegistryRows(code, { ...(asOf ? { asOf } : {}), q, cursor: pageParam }),
    initialPageParam: null as string | null,
    getNextPageParam: (page) => page.nextCursor ?? undefined,
    enabled,
    refetchOnWindowFocus: false,
  });
}

/** The most rows the server gives in one page: for a list without a search the rest could not be chosen at all. */
export const LookupWholePage = 500;

/** `Lookup` picker options: up to `limit` target entries by substring (§8.4). */
export function useLookupOptions(targetCode: string | null, search: string, asOf: string | null, limit = 50) {
  return useQuery({
    queryKey: ['registries', 'rows', targetCode ?? '', asOf ?? '', search, 'pick', limit],
    queryFn: () =>
      getRegistryRows(targetCode ?? '', { ...(asOf ? { asOf } : {}), q: search, limit }),
    enabled: targetCode !== null,
    staleTime: 30_000,
  });
}

/** The `Lookup` target name for the picker and the cell label. */
export function lookupLabel(row: Pick<RegistryRow, 'code' | 'display'>): string {
  return row.display === row.code ? row.code : `${row.display} (${row.code})`;
}

/** How many pages of 500 the `Lookup` matching scans before giving up. */
const LookupResolvePages = 10;

/** The target entry of a pasted text. */
export interface LookupHit {
  readonly id: string;
  readonly display: string;
}

/** The search read only a part of the entries with this text, and the part does not settle which one is meant. */
export interface LookupCut {
  readonly part: ListPart;
}

/** `null` — all entries were read, and none or several fit (or the request was refused). */
export type LookupMatch = LookupHit | LookupCut | null;

/**
 * Matching pasted text to a `Lookup` target entry — by code or name, case-
 * insensitive (§8.4 "Paste from Excel"). Several matches or none — `null`: the target must not be guessed,
 * because the cell stores an id, and a guessed one would read as entered by the person.
 *
 * When the search was cut, only an equal code is a match: a code is unique in its registry, while an entry with the same name (or with
 * this text as its code) may be among those not read. Otherwise the answer is `LookupCut`, not "no match".
 */
export async function resolveLookup(
  targetCode: string,
  text: string,
  asOf: string | null,
): Promise<LookupMatch> {
  const wanted = text.trim().toLocaleLowerCase();
  if (wanted === '') return null;

  // ⚠ `q` is a SUBSTRING of the code, name and text fields, the server sorts by Id: an exact match of a short code
  // (`N2`) might not land in the first twenty, and the cell stayed "unmatched" (L9-08). So —
  // the largest page and a cursor walk (the API has no exact code filter).
  const items: RegistryRow[] = [];
  let cursor: string | null = null;
  let total: number | null = null;
  for (let pages = 0; pages < LookupResolvePages; pages += 1) {
    const page = await getRegistryRows(targetCode, { ...(asOf ? { asOf } : {}), q: text.trim(), cursor, limit: 500 });
    items.push(...page.items);
    cursor = page.nextCursor ?? null;
    total = page.totalCount ?? null;
    if (cursor === null) break;
  }
  const byCode = items.filter((row) => row.code.toLocaleLowerCase() === wanted);
  if (cursor !== null && byCode.length !== 1) return { part: { shown: items.length, total } };
  const matches = byCode.length > 0 ? byCode : items.filter((row) => row.display.toLocaleLowerCase() === wanted);
  const only = matches.length === 1 ? matches[0] : undefined;

  return only === undefined ? null : { id: String(only.id), display: lookupLabel(only) };
}

/** How many `Lookup` matching requests of a paste run at once. */
export const LookupPasteConcurrency = 4;

/**
 * Matching all `Lookup`s of one paste (§8.4): identical "target + text" pairs are resolved ONCE
 * (case-insensitive), up to `LookupPasteConcurrency` requests at once.
 *
 * ⚠ A request refusal (403 on the target, network) — `null`, like "not found": the paste does not break off
 * halfway silently, and the person sees the counter of unmatched cells.
 *
 * @returns A function "target, text → `LookupMatch`" over the already resolved pairs.
 */
export async function resolveLookups(
  requests: readonly { readonly target: string; readonly text: string }[],
  asOf: string | null,
  concurrency: number = LookupPasteConcurrency,
): Promise<(target: string, text: string) => LookupMatch> {
  const keyOf = (target: string, text: string): string => `${target}\u0000${text.trim().toLocaleLowerCase()}`;
  const pending = new Map<string, { target: string; text: string }>();
  for (const request of requests) pending.set(keyOf(request.target, request.text), request);

  const found = new Map<string, LookupMatch>();
  const queue = [...pending.entries()];
  const worker = async (): Promise<void> => {
    for (let next = queue.shift(); next !== undefined; next = queue.shift()) {
      const [key, { target, text }] = next;
      try {
        found.set(key, await resolveLookup(target, text, asOf));
      } catch {
        found.set(key, null);
      }
    }
  };
  await Promise.all(Array.from({ length: Math.max(1, Math.min(concurrency, queue.length)) }, worker));

  return (target, text) => found.get(keyOf(target, text)) ?? null;
}


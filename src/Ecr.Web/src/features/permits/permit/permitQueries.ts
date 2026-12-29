import { useMemo } from 'react';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { UnitRef } from '@/api/types';
import { getPermit } from '../api/permitsApi';
import { getPermitType } from '../api/typesApi';
import type { Permit, PermitType } from '../api/types';
import { unitLabels } from './unitLabels';

/*
 * Permit header queries — separate from `usePermitData.ts` (D-132, `PermitPage` route budget): the page and Overview
 * take only the permit, type and units, while the table rows and pickers (`useQueries`, row model, paste parsing) are needed
 * only by the table tab, which ships as a separate chunk. `usePermitData.ts` re-exports everything from here — imports do not change.
 */

/*
 * Cache keys. All under `['permits', …]`: after any action on a permit the whole instances subdomain is reset
 * (`permitScope`), while types (`['permits','types',…]`) are not touched by this screen — the type editor has its own cache.
 */
export const permitKeys = {
  item: (id: number) => ['permits', 'item', id] as const,
  type: (code: string) => ['permits', 'permit-type', code] as const,
  rows: (registryCode: string, permitId: number) => ['permits', 'rows', registryCode, permitId] as const,
  list: (code: string, scope: string) => ['permits', 'pick', code, scope] as const,
  /** Entries of one level (`/entries?level=`), e.g. only NAE sources: separate from the full `list` (`/rows`) of the same registry. */
  levelList: (code: string, level: string) => ['permits', 'pick', code, 'level', level] as const,
  scope: ['permits'] as const,
};

/** Permit: header, state, tables with totals. */
export function usePermit(id: number) {
  return useQuery<Permit>({
    queryKey: permitKeys.item(id),
    queryFn: () => getPermit(id),
    enabled: Number.isInteger(id) && id > 0,
  });
}

/**
 * Type definition (table columns).
 *
 * ⚠ `GET /permit-types/{code}` returns the DRAFT if there is one, while permit rows live in the registries of the PUBLISHED
 * version. While the type has unpublished changes, the columns here may differ from the table registry; the server on write
 * will answer with a field error rather than silently lose a value.
 */
export function usePermitTypeDefinition(code: string | undefined) {
  return useQuery<PermitType>({
    queryKey: permitKeys.type(code ?? ''),
    queryFn: () => getPermitType(code ?? ''),
    enabled: code !== undefined && code !== '',
  });
}

/** Units of measure (the `['units']` cache is shared with the editors). */
export function useUnitLabels(enabled: boolean): ReadonlyMap<number, string> {
  const query = useQuery({
    queryKey: queryKeys.units.all(),
    queryFn: () => apiFetch<UnitRef[]>('/api/v1/units'),
    enabled,
  });
  return useMemo(() => unitLabels(query.data ?? []), [query.data]);
}

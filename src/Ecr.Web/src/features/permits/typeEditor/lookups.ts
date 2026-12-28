import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryDefDto, UnitRef } from '@/api/types';
import { unitNames } from '@/features/units/unitChoice';

/*
 * Inspector reference data (Permits, PM-08b): units of measure and shared registries. The same queries and
 * keys as in the grid and the document header, so the cache is shared.
 */

const HourMs = 60 * 60 * 1000;

export interface Units {
  readonly query: UseQueryResult<UnitRef[]>;
  readonly list: readonly UnitRef[];
  /** Name of the unit by identifier, with the code beside a symbol that two units share; unknown — empty: a bare number next to a value reads as a unit. */
  readonly symbolOf: (unitId: number) => string;
}

export function useUnits(): Units {
  const query = useQuery({
    queryKey: queryKeys.units.all(),
    queryFn: () => apiFetch<UnitRef[]>('/api/v1/units'),
    staleTime: HourMs,
  });
  const list = query.data ?? [];
  const nameOf = unitNames(list);

  return {
    query,
    list,
    symbolOf: (unitId) => {
      const unit = list.find((known) => known.id === unitId);
      return unit === undefined ? '' : nameOf(unit);
    },
  };
}

/** Shared registries for the "A shared registry" list. The server does not return hidden type registries. */
export function useSharedRegistries(enabled: boolean): UseQueryResult<RegistryDefDto[]> {
  return useQuery({
    queryKey: queryKeys.registries.list(),
    queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries'),
    enabled,
    retry: false,
  });
}

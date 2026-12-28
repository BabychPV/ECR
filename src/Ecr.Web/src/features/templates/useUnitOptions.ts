import { useMemo } from 'react';
import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { UnitRef } from '@/api/types';
import { unitChoice } from '@/features/units/unitChoice';

/** The unit catalogue as choices of a column or a row; it rarely changes, so all forms share one answer for an hour. */
export function useUnitOptions(enabled: boolean): {
  readonly units: UseQueryResult<UnitRef[]>;
  readonly unitOptions: { value: string; label: string }[];
} {
  const units = useQuery({
    queryKey: queryKeys.units.all(),
    queryFn: () => apiFetch<UnitRef[]>('/api/v1/units'),
    staleTime: 60 * 60 * 1000,
    enabled,
  });

  const unitOptions = useMemo(
    () => (units.data ?? []).map((unit) => ({ value: String(unit.id), label: unitChoice(unit) })),
    [units.data],
  );

  return { units, unitOptions };
}

import { useMemo } from 'react';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { UnitRef } from '@/api/types';
import { toUnitOptions, type UnitOption } from './names';

/**
 * Units for the column dialogs (Permits, PM-08c).
 *
 * ⚠ The key `['units']` is the same as in the methodology panels and the reference data editor: the cache is
 * shared, there will be no second request for the list. Only the dialog host reads it — the dialogs themselves
 * receive units as a prop.
 */
export function useUnitOptions(enabled: boolean): {
  readonly units: readonly UnitOption[];
  readonly isPending: boolean;
} {
  const query = useQuery({
    queryKey: queryKeys.units.all(),
    queryFn: () => apiFetch<UnitRef[]>('/api/v1/units'),
    enabled,
  });

  const units = useMemo(() => toUnitOptions(query.data ?? []), [query.data]);

  return { units, isPending: enabled && query.isPending };
}

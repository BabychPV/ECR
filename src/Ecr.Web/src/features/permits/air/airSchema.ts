import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * ✎ no-hardcode-templates PR9c: коди типу дозволу AIR і двох його таблиць імпорту — від сервера (`AirLimitsSchema`), не з
 * коду клієнта. Незмінні за життя сервера, тож читаються один раз.
 */
export type AirSchema = components['schemas']['AirLimitsSchemaDto'];

export const airSchemaKey = ['permits', 'air', 'schema'] as const;

export function getAirSchema(): Promise<AirSchema> {
  return apiFetch<AirSchema>('/api/v1/air-limits/schema');
}

export function useAirSchema(enabled = true) {
  return useQuery<AirSchema>({ queryKey: airSchemaKey, queryFn: getAirSchema, enabled, staleTime: Infinity });
}

/** Таблиці, які показує вкладка «Sources & parameters» (а не загальні вкладки таблиць дозволу). */
export function airOwnTables(schema: AirSchema): ReadonlySet<string> {
  return new Set([schema.sourcesTable, schema.substancesTable]);
}

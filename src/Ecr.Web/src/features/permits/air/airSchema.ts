import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * ✎ no-hardcode-templates PR9c: the codes of the AIR permit type and its two import tables — from the server (`AirLimitsSchema`), not from the
 * client code. Immutable during the server's lifetime, so read once.
 */
export type AirSchema = components['schemas']['AirLimitsSchemaDto'];

export const airSchemaKey = ['permits', 'air', 'schema'] as const;

export function getAirSchema(): Promise<AirSchema> {
  return apiFetch<AirSchema>('/api/v1/air-limits/schema');
}

export function useAirSchema(enabled = true) {
  return useQuery<AirSchema>({ queryKey: airSchemaKey, queryFn: getAirSchema, enabled, staleTime: Infinity });
}

/** Tables shown by the "Sources & parameters" tab (not the permit's general table tabs). */
export function airOwnTables(schema: AirSchema): ReadonlySet<string> {
  return new Set([schema.sourcesTable, schema.substancesTable]);
}

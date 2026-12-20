import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * ✎ no-hardcode-templates PR9: system registry codes come from the server by role (`GET /registries/system-codes`):
 * a registry with the role in the database, otherwise — the code the provisioning will create it with. The client knows only roles (application functions), not the
 * customer's registry codes.
 */
export const SystemRegistryRole = {
  GasStream: 'gas.stream',
  GasCase: 'gas.case',
  GasComposition: 'gas.composition',
  NaeTree: 'nae.tree',
  AirRegion: 'air.region',
  AirArea: 'air.area',
} as const;

export type SystemRegistryRoleName = (typeof SystemRegistryRole)[keyof typeof SystemRegistryRole];

/** Role → code. */
export type SystemRegistryCodes = ReadonlyMap<string, string>;

type SystemRegistryCodeDto = components['schemas']['SystemRegistryCodeDto'];

/** The cache key: in the `registries` domain, so saving a registry description (resetting `registries`) re-reads the codes too. */
export const systemRegistryCodesKey = ['registries', 'systemCodes'] as const;

export async function fetchSystemRegistryCodes(): Promise<SystemRegistryCodes> {
  const rows = await apiFetch<SystemRegistryCodeDto[]>('/api/v1/registries/system-codes');

  return new Map(rows.map((row) => [row.role, row.code]));
}

/** System registry codes (rarely change — no re-read on window focus). */
export function useSystemRegistryCodes() {
  return useQuery({
    queryKey: systemRegistryCodesKey,
    queryFn: fetchSystemRegistryCodes,
    staleTime: 5 * 60_000,
    refetchOnWindowFocus: false,
  });
}

/** The registry code with a role; `null` — codes are not loaded yet or there is no role. */
export function systemRegistryCode(codes: SystemRegistryCodes | undefined, role: SystemRegistryRoleName): string | null {
  return codes?.get(role) ?? null;
}

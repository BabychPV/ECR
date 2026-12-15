import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/**
 * ✎ no-hardcode-templates PR9: коди системних довідників приходять із сервера за роллю (`GET /registries/system-codes`):
 * довідник із роллю в базі, інакше — код, з яким його створить провізія. Клієнт знає лише ролі (функції застосунку), не коди
 * довідників замовника.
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

/** Роль → код. */
export type SystemRegistryCodes = ReadonlyMap<string, string>;

type SystemRegistryCodeDto = components['schemas']['SystemRegistryCodeDto'];

/** Ключ кешу: у домені `registries`, тож збереження опису довідника (скидання `registries`) перечитує й коди. */
export const systemRegistryCodesKey = ['registries', 'systemCodes'] as const;

export async function fetchSystemRegistryCodes(): Promise<SystemRegistryCodes> {
  const rows = await apiFetch<SystemRegistryCodeDto[]>('/api/v1/registries/system-codes');

  return new Map(rows.map((row) => [row.role, row.code]));
}

/** Коди системних довідників (рідко змінюються — без перечитування на фокусі вікна). */
export function useSystemRegistryCodes() {
  return useQuery({
    queryKey: systemRegistryCodesKey,
    queryFn: fetchSystemRegistryCodes,
    staleTime: 5 * 60_000,
    refetchOnWindowFocus: false,
  });
}

/** Код довідника з роллю; `null` — коди ще не завантажено або ролі немає. */
export function systemRegistryCode(codes: SystemRegistryCodes | undefined, role: SystemRegistryRoleName): string | null {
  return codes?.get(role) ?? null;
}

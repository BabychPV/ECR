import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Who uses a field and whether it can be retired. */
export type RegistryFieldUsage = components['schemas']['RegistryFieldUsageDto'];

// ⚠ Each address is written in full: the endpoint coverage guard looks for the literal next to the method.

export function registryFieldUsage(code: string, fieldCode: string): Promise<RegistryFieldUsage> {
  return apiFetch<RegistryFieldUsage>(
    `/api/v1/registries/${encodeURIComponent(code)}/fields/${encodeURIComponent(fieldCode)}/usage`,
  );
}

export function retireRegistryField(code: string, fieldCode: string, reason: string, definitionVersion: number): Promise<unknown> {
  return apiFetch(`/api/v1/registries/${encodeURIComponent(code)}/fields/${encodeURIComponent(fieldCode)}/retire`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'If-Match': `"${definitionVersion}"` },
    body: JSON.stringify({ reason }),
  });
}

export function bringBackRegistryField(code: string, fieldCode: string, reason: string, definitionVersion: number): Promise<unknown> {
  return apiFetch(`/api/v1/registries/${encodeURIComponent(code)}/fields/${encodeURIComponent(fieldCode)}/bring-back`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'If-Match': `"${definitionVersion}"` },
    body: JSON.stringify({ reason }),
  });
}

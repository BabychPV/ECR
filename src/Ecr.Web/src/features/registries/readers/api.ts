import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Which formulas and scripts read the values about to be changed. */
export type RegistryValueReaders = components['schemas']['RegistryValueReadersDto'];

export function registryValueReaders(code: string, fields: readonly string[]): Promise<RegistryValueReaders> {
  const query = fields.map((field) => `field=${encodeURIComponent(field)}`).join('&');

  return apiFetch<RegistryValueReaders>(`/api/v1/registries/${encodeURIComponent(code)}/value-readers?${query}`);
}

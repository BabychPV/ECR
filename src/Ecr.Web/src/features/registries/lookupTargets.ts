import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryDefDto } from '@/api/types';
import { useSession } from '@/shared/session/useSession';

/** The Lookup target kind, determined by the SERVER (`RegistryDefDto.kind`); no field — an ordinary registry. */
export type LookupTargetKind = NonNullable<RegistryDefDto['kind']>;

/**
 * The target kind by the server flag.
 *
 * ⛔ NOT by the code prefix (`PRM_`/`PRMG_`): the kind is the server's answer (`RegistryDefDto.kind`), and a registry that happens
 * to be called `PRM_…` stays a registry. A missing field (old server, stub) — `Dictionary`.
 */
export function lookupTargetKind(registry: Pick<RegistryDefDto, 'kind'>): LookupTargetKind {
  return registry.kind ?? 'Dictionary';
}

/** Whether the target belongs to the "Permits" group (a permit type header or a type group): its entries are permits. */
export function isPermitTarget(registry: Pick<RegistryDefDto, 'kind'>): boolean {
  return lookupTargetKind(registry) !== 'Dictionary';
}

/**
 * The Lookup targets query: the ordinary registry list PLUS the headers of published permit types and the type groups.
 *
 * ⛔ A separate key and a separate request: the general `GET /api/v1/registries` hides `PRM_*`/`PRMG_*` deliberately (the
 * "Registries" list), while the template constructor (header field, column) and the document pickers address the target by identifier.
 * The rights are the same: `Registry.View` and the registry prohibition.
 */
export function lookupTargetsQuery(): {
  queryKey: readonly unknown[];
  queryFn: () => Promise<RegistryDefDto[]>;
} {
  return {
    queryKey: queryKeys.registries.lookupTargets(),
    queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries?includePermitHeaders=true'),
  };
}

/**
 * Lookup targets of one document — for a reader WITHOUT a global `Registry.View` (a substitute: the right from the project role of the document
 * the server knows, but `/me` does not show). The server returns only the registries of this document whose entries the reader may choose.
 */
export function documentLookupTargetsQuery(documentId: number): ReturnType<typeof lookupTargetsQuery> {
  return {
    queryKey: queryKeys.registries.documentLookupTargets(documentId),
    queryFn: () => apiFetch<RegistryDefDto[]>(`/api/v1/registries?includePermitHeaders=true&documentId=${String(documentId)}`),
  };
}

/**
 * The source of document Lookup targets. `accessDocumentId` — the document whose project the right is taken from: entry requests
 * carry it too (`?accessDocumentId=`); `null` — the right is global, requests and cache keys as before.
 *
 * ⚠ The profile is not read yet — treated as with the global right (the former behaviour): the document page is not drawn without a profile.
 */
export function useLookupTargetsSource(documentId: number): {
  query: ReturnType<typeof lookupTargetsQuery>;
  accessDocumentId: number | null;
} {
  const permissions = useSession().data?.permissions;
  const scoped = permissions !== undefined && !permissions.includes('Registry.View');

  return scoped
    ? { query: documentLookupTargetsQuery(documentId), accessDocumentId: documentId }
    : { query: lookupTargetsQuery(), accessDocumentId: null };
}

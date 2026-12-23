import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { SystemRegistryRole, systemRegistryCode, useSystemRegistryCodes } from '@/features/registries/systemRegistryCodes';
import { saveBatch, type RegistryBatchResult } from '@/features/registries/rows/api';
import {
  analyseAirImport,
  applyAirImport,
  deleteImportProfile,
  getAirLimits,
  getAirScopeCodes,
  getAirScopeFields,
  getImportProfile,
  getNaeTree,
  listImportProfiles,
  previewAirImport,
  saveImportProfile,
  type AirScopeForm,
} from './airApi';
import type {
  AirAnalysis,
  AirImportOptions,
  AirImportResult,
  AirLimitsPermit,
  AirPreview,
  AirScopeCodes,
  AirScopeFields,
  ImportProfile,
  ImportProfileSummary,
  NaeTree,
  SaveImportProfileRequest,
} from './airTypes';

/*
 * Cache keys — under `['permits', …]`: any action on a permit (`permitScope`) resets the card too. Local, not in
 * `api/queryKeys.ts`: nobody outside `features/permits/air` reads the keys.
 */
export const airKeys = {
  card: (permitId: number) => ['permits', 'air', 'card', permitId] as const,
  profiles: ['permits', 'air', 'profiles'] as const,
  profile: (code: string) => ['permits', 'air', 'profile', code] as const,
  tree: ['permits', 'air', 'nae-tree'] as const,
  scope: ['permits', 'air', 'scope-codes'] as const,
  scopeFields: (typeCode: string) => ['permits', 'air', 'scope-fields', typeCode] as const,
};

/**
 * Permit card. ⚠ `structuralSharing: false`: a permit has hundreds of sources and thousands of substances; matching a new slice against the
 * old one node by node costs more than replacing it whole (lesson of `features/grid/sliceCache.ts`), and reference
 * stability of the parts is not needed by anyone here.
 */
export function useAirLimits(permitId: number) {
  return useQuery<AirLimitsPermit>({
    queryKey: airKeys.card(permitId),
    queryFn: () => getAirLimits(permitId),
    enabled: Number.isInteger(permitId) && permitId > 0,
    structuralSharing: false,
  });
}

export function useImportProfiles() {
  return useQuery<ImportProfileSummary[]>({ queryKey: airKeys.profiles, queryFn: listImportProfiles });
}

export function useImportProfile(code: string | undefined) {
  return useQuery<ImportProfile>({
    queryKey: airKeys.profile(code ?? ''),
    queryFn: () => getImportProfile(code ?? ''),
    enabled: code !== undefined && code !== '',
  });
}

/** State of the NAE tree for the "missing NAE" step (what `PreviewStep` reads). */
export interface NaeTreeState {
  readonly data: NaeTree | undefined;
  readonly isSuccess: boolean;
  readonly isError: boolean;
  readonly error: unknown;
  readonly refetch: () => unknown;
}

/**
 * NAE tree for choosing the "create under" node. Loaded only when there is something to resolve.
 * ✎ #1243 review: system registry codes did not arrive — an error (with retry), not an eternally empty choice; no role `nae.tree`
 * — the tree is empty (hint "create nodes").
 */
export function useNaeTree(enabled: boolean): NaeTreeState {
  const systemCodes = useSystemRegistryCodes();
  const registryCode = systemRegistryCode(systemCodes.data, SystemRegistryRole.NaeTree);

  const tree = useQuery<NaeTree>({
    queryKey: airKeys.tree,
    queryFn: () => getNaeTree(registryCode ?? ''),
    enabled: enabled && registryCode !== null,
    structuralSharing: false,
    // The wizard sends the user to the NAE structure page in another tab to create nodes: coming back must re-read the tree even
    // within the default 30 s `staleTime` (`'always'`), or the hint would keep saying there are no nodes.
    refetchOnWindowFocus: 'always',
  });
  if (!enabled) return tree;
  if (systemCodes.isError) {
    return { data: undefined, isSuccess: false, isError: true, error: systemCodes.error, refetch: () => systemCodes.refetch() };
  }
  if (systemCodes.isSuccess && registryCode === null) {
    return { data: undefined, isSuccess: true, isError: false, error: null, refetch: () => systemCodes.refetch() };
  }

  return tree;
}

export interface AirImportCall {
  readonly file: File;
  readonly options: AirImportOptions;
  /** Import scope fields (preview/apply only). */
  readonly scope?: AirScopeForm;
}

/**
 * File layout. ⚠ `handled`: the refusal is shown by the wizard step itself (step banner), the global grid does not throw a toast —
 * otherwise one refusal would give two notifications (L9-01).
 */
export function useAnalyseAirImport() {
  return useMutation<AirAnalysis, Error, AirImportCall>({
    mutationFn: ({ file, options }) => analyseAirImport(file, options),
    meta: { handled: true },
  });
}

export function usePreviewAirImport(permitId: number) {
  return useMutation<AirPreview, Error, AirImportCall>({
    mutationFn: ({ file, options, scope }) => previewAirImport(permitId, file, options, scope),
    meta: { handled: true },
  });
}

/** Apply; after success resets the whole `['permits']` subdomain (card, header, table row counters). */
export function useApplyAirImport(permitId: number) {
  const client = useQueryClient();

  return useMutation<AirImportResult, Error, AirImportCall>({
    mutationFn: ({ file, options, scope }) => applyAirImport(permitId, file, options, scope),
    meta: { handled: true },
    onSuccess: () => client.invalidateQueries({ queryKey: ['permits'] }),
  });
}

export function useSaveImportProfile() {
  const client = useQueryClient();

  return useMutation<ImportProfile, Error, { readonly code: string; readonly body: SaveImportProfileRequest }>({
    mutationFn: ({ code, body }) => saveImportProfile(code, body),
    meta: { handled: true },
    onSuccess: (saved) => {
      client.setQueryData(airKeys.profile(saved.code), saved);
      return client.invalidateQueries({ queryKey: airKeys.profiles });
    },
  });
}

/** Pass 3: deletes a profile with the token it was read with; the list and the profile's own entry are refreshed. */
export function useDeleteImportProfile() {
  const client = useQueryClient();

  return useMutation<void, Error, { readonly code: string; readonly rowVersion: string }>({
    mutationFn: ({ code, rowVersion }) => deleteImportProfile(code, rowVersion),
    meta: { handled: true },
    onSuccess: (_done, { code }) => {
      client.removeQueries({ queryKey: airKeys.profile(code) });
      return client.invalidateQueries({ queryKey: airKeys.profiles });
    },
  });
}

/** Write of one card row (source or substance) by the shared registry batch write. */
export interface AirRowSave {
  /** Table registry (`sourcesRegistryCode` / `substancesRegistryCode` of the card). */
  readonly registryCode: string;
  readonly id: number;
  /** `version` of the row from the card — the batch `baseVersion`; a stale one gives the row error `entryChanged`. */
  readonly version: string | null;
  readonly values: Readonly<Record<string, string | number | null>>;
}

/**
 * P1 07.11: editing a row on the card — through the same `POST /registries/{code}/entries/batch` as the permit table grid (there is no new
 * write path). The report is always 200: `applied: false` — nothing written, the reason is in `rows[].errors`. After any
 * result the card is re-read (fresh row version; after `entryChanged` — someone else's values).
 */
export function useSaveAirRow(permitId: number) {
  const client = useQueryClient();

  return useMutation<RegistryBatchResult, Error, AirRowSave>({
    mutationFn: ({ registryCode, id, version, values }) =>
      saveBatch(registryCode, [{ clientRowId: `air-${String(id)}`, op: 'upsert', id, code: null, baseVersion: version, values: { ...values } }], false),
    meta: { handled: true },
    onSettled: () => client.invalidateQueries({ queryKey: airKeys.card(permitId) }),
  });
}

/** Regions and areas of the NAE tree: which Region has areas (scope step). */
export function useAirScopeCodes() {
  return useQuery<AirScopeCodes>({ queryKey: airKeys.scope, queryFn: getAirScopeCodes });
}

/** AIR-ON-AIR: how REGION / AREA are configured on the AIR type, with their values (scope step). */
export function useAirScopeFields(typeCode: string) {
  return useQuery<AirScopeFields>({ queryKey: airKeys.scopeFields(typeCode), queryFn: () => getAirScopeFields(typeCode) });
}

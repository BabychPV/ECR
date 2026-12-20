import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { queryKeys } from '@/api/queryKeys';
import { localized } from '@/shared/i18n/localized';
import { fetchAllPermitTypes } from '@/features/permits/types/useTypes';
import { typesKeys } from '@/features/permits/types/typesKeys';

type RegistryDefDto = components['schemas']['RegistryDefDto'];

/** Join target for the hint: the code that goes into the dataset description and the name in the user's language. */
export interface JoinTargetOption {
  readonly code: string;
  readonly name: string;
}

/** A permit type with its tables. */
export interface JoinPermitTypeOption extends JoinTargetOption {
  readonly tables: readonly JoinTargetOption[];
}

/** Join target lists. Empty until loaded or if the user has no right to read them. */
export interface JoinTargetLists {
  readonly permitTypes: readonly JoinPermitTypeOption[];
  readonly registries: readonly JoinTargetOption[];
}

/**
 * Lists of permit types (with tables) and registers — hints for the «code» fields in a join (`PLAN.md` 14.6).
 *
 * ⚠ These are HINTS, not restrictions: both lists are read with the right `Registry.View`, which the dataset author may not
 * have, and `rpt.pt_*` views are built only for published types. So the field stays free for input, and
 * a list read error is not shown — whether the target exists is told by the «view found / not found» line under the field.
 * The cache keys are the same as in the permit type and register screens: there is no extra request if they were already opened.
 */
export function useJoinTargetLists(enabled: boolean): JoinTargetLists {
  const types = useQuery({
    queryKey: typesKeys.list(),
    queryFn: fetchAllPermitTypes,
    enabled,
    retry: false,
  });
  const registries = useQuery({
    queryKey: queryKeys.registries.list(),
    queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries'),
    enabled,
    retry: false,
  });

  return {
    permitTypes: (types.data ?? []).map((item) => ({
      code: item.code,
      name: localized(item.nameL10n),
      tables: item.tables.map((table) => ({ code: table.code, name: localized(table.nameL10n) })),
    })),
    registries: (registries.data ?? []).map((item) => ({ code: item.code, name: localized(item.nameL10n) })),
  };
}

/** A permit key candidate from the source description (`source-columns`): where the permit comes from and the column or field code. */
export interface PermitKeyCandidate {
  readonly source: 'Row' | 'Header';
  readonly code: string;
}

/**
 * The permit join key by the application rule (`PLAN.md` 14.8): a row reference column, otherwise a header field.
 *
 * The server returns candidates already in this order, so the first is taken. The key is the companion `<Code>_Id` (the register
 * entry Id): for the permit header it equals `_EntryId` of the view `rpt.pt_<Type>`, for the permit table — its `_PermitId`.
 * For other join kinds and without candidates — empty: the key is set by a person.
 */
export function permitJoinKeys(
  kind: string,
  candidates: readonly PermitKeyCandidate[] | null | undefined,
  headerAlias: string,
): { source: string; target: string; from: string | null }[] {
  const first = candidates?.[0];
  if (first === undefined || (kind !== 'PermitHeader' && kind !== 'PermitTable')) return [];
  return [
    {
      source: `${first.code}_Id`,
      target: kind === 'PermitHeader' ? '_EntryId' : '_PermitId',
      from: first.source === 'Header' ? headerAlias : null,
    },
  ];
}

/**
 * The permit join key for the «External calculation» source: the flow row's permit is its column `_PermitId`
 * (the flow has no document header). For other join kinds the key is set by the author.
 */
export function calcPermitJoinKeys(kind: string): { source: string; target: string; from: string | null }[] {
  if (kind !== 'PermitHeader' && kind !== 'PermitTable') return [];
  return [{ source: '_PermitId', target: kind === 'PermitHeader' ? '_EntryId' : '_PermitId', from: null }];
}

/** Codes for the hint of the «target code» field by join kind. */
export function targetCodeOptions(lists: JoinTargetLists, kind: string): readonly JoinTargetOption[] {
  if (kind === 'PermitHeader' || kind === 'PermitTable') return lists.permitTypes;
  if (kind === 'Registry') return lists.registries;
  return [];
}

/** Tables of the selected permit type; the type code is compared case-insensitively, as on the server. */
export function permitTableOptions(lists: JoinTargetLists, permitType: string): readonly JoinTargetOption[] {
  const wanted = permitType.trim().toLocaleLowerCase();
  return lists.permitTypes.find((item) => item.code.toLocaleLowerCase() === wanted)?.tables ?? [];
}

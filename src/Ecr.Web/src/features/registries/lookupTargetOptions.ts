import { useQuery } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryDefDto, RegistryTargetDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { isPermitTarget, lookupTargetKind } from './lookupTargets';

// Apart from `lookupTargets.ts`: the choice list of a target is not needed by the grid (bundle budget).

/** Whether the target entries are read in the document project WINDOW (`?documentId=`), not at a date (`?asOf=`): the header and the group. */
export function usesDocumentWindow(registry: Pick<RegistryDefDto, 'kind'>): boolean {
  return isPermitTarget(registry);
}

/** The target label in the choice list: "Name (CODE)"; for a permit header — "Permits: Name (PRM_CODE)". */
export function lookupTargetLabel(registry: Pick<RegistryDefDto, 'code' | 'nameL10n' | 'kind'>): string {
  const name = localized(registry.nameL10n);

  return lookupTargetKind(registry) === 'PermitHeader'
    ? t('registries.permitHeaderOption', { name, code: registry.code })
    : `${name} (${registry.code})`;
}

export interface LookupTargetOption {
  value: string;
  label: string;
  /** The second row of an option (permit type group only): the group description in the user's language; without a description there is no field. */
  description?: string;
}

export interface LookupTargetGroup {
  group: string;
  items: LookupTargetOption[];
}

export type LookupTargetData = LookupTargetOption[] | LookupTargetGroup[];

/**
 * The option of the current target that is not in the list. The details from `GET /registries/by-id/{id}` (`known`) give the name and code (for
 * a group also the description; an inactive one — with a mark); without them (404/403 alike, no explanation why - S18) the label with the id stays.
 */
function unlistedOption(id: number, known: RegistryTargetDto | null): LookupTargetOption {
  if (known === null) return { value: String(id), label: t('registries.lookupTargetUnlisted', { id: String(id) }) };

  const label = lookupTargetLabel(known);
  const option: LookupTargetOption = {
    value: String(id),
    label: known.isActive ? label : t('registries.lookupTargetInactive', { label }),
  };
  if (known.kind === 'PermitGroup') {
    const description = localized(known.descriptionL10n).trim();
    if (description !== '') option.description = description;
  }

  return option;
}

/** Details of the current target by id: only when it is NOT in the target list; a refusal (404/403) - `null`, without an error. */
export function unlistedTargetQuery(id: number): {
  queryKey: ReturnType<typeof queryKeys.registries.target>;
  queryFn: () => Promise<RegistryTargetDto | null>;
  staleTime: number;
  retry: false;
} {
  return {
    queryKey: queryKeys.registries.target(id),
    // ⛔ 404 (absent or forbidden - the same answer) and 403 are not disclosed: the label stays "Not in the list".
    queryFn: async () => {
      try {
        return await apiFetch<RegistryTargetDto>(`/api/v1/registries/by-id/${String(id)}`);
      } catch (error) {
        if (error instanceof EcrApiError && (error.problem.status === 404 || error.problem.status === 403)) return null;
        throw error;
      }
    },
    staleTime: 5 * 60_000,
    retry: false,
  };
}

/**
 * `Select` data for choosing a Lookup target: the "Permits" group FIRST (permit type headers and type groups — by the server `kind`),
 * then "Dictionaries".
 *
 * ⚠ Without permits in the response (no published types or no right) - a flat list of registries, as before:
 * an empty group is not drawn. This is not an error and not a separate message.
 *
 * ⚠ `currentId` - the CURRENT target of the column/field. It may be missing from the list (the group was deactivated, no right, the registry
 * was removed): without an option `Select` would show an empty value, and the template author would think the target is not set. Then at the end
 * a separate option with the identifier appears - it keeps the value visible and does not let it be lost silently.
 */
export function lookupTargetSelectData(
  registries: readonly RegistryDefDto[],
  currentId: number | null = null,
  known: RegistryTargetDto | null = null,
): LookupTargetData {
  const toOption = (registry: RegistryDefDto): LookupTargetOption => {
    const option: LookupTargetOption = { value: String(registry.id), label: lookupTargetLabel(registry) };
    if (lookupTargetKind(registry) === 'PermitGroup') {
      const description = localized(registry.descriptionL10n).trim();
      if (description !== '') option.description = description;
    }

    return option;
  };
  const permits = registries.filter(isPermitTarget).map(toOption);
  const dictionaries = registries.filter((registry) => !isPermitTarget(registry)).map(toOption);
  const unlisted: LookupTargetOption | null =
    currentId !== null && !registries.some((registry) => registry.id === currentId)
      ? unlistedOption(currentId, known?.id === currentId ? known : null)
      : null;

  if (permits.length === 0 && unlisted === null) return dictionaries;

  const groups: LookupTargetGroup[] = [];
  if (permits.length > 0) groups.push({ group: t('registries.lookupGroup.permits'), items: permits });
  if (dictionaries.length > 0) groups.push({ group: t('registries.lookupGroup.dictionaries'), items: dictionaries });
  if (unlisted !== null) groups.push({ group: t('registries.lookupGroup.unlisted'), items: [unlisted] });

  return groups;
}

/**
 * Details of the current target that is not in the target list (`GET /registries/by-id/{id}`). The request is LAZY: only when
 * the list has arrived, the target is set and it is not in it; a target in the list - no request. A refusal - `null` (label with the id).
 */
export function useUnlistedTarget(currentId: number | null, targets: readonly RegistryDefDto[] | undefined): RegistryTargetDto | null {
  const outside = currentId !== null && targets !== undefined && !targets.some((registry) => registry.id === currentId);
  const query = useQuery({ ...unlistedTargetQuery(currentId ?? 0), enabled: outside });

  return outside ? (query.data ?? null) : null;
}

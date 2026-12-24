import { useQuery } from '@tanstack/react-query';
import { getPermitTypeUsage } from '../../api/typesApi';
import type { PermitType } from '../../api/types';
import { hasPublishedVersion } from '../../lib/typeStatus';
import { typeEditorKeys } from '../typeEditorKeys';
import { sameCode } from './headerRoles';

/** How many permits have a value in a published header field; `null` - the number is not known (yet). */
export interface PublishedFieldUse {
  readonly permits: number | null;
}

export interface HeaderUsage {
  /** Permits of the type; 0 for a type never published. */
  readonly permitCount: number;
  /** `undefined` - the field is only in this draft: it may be removed and may change its type. */
  readonly publishedUse: (code: string) => PublishedFieldUse | undefined;
}

/**
 * What permits hold in the published header. While the answer is on its way, or when it failed, every field that is not
 * known to be new counts as published: the server would refuse the change anyway.
 */
export function useHeaderUsage(type: PermitType, enabled = true): HeaderUsage {
  const asks = enabled && hasPublishedVersion(type);
  const usage = useQuery({
    queryKey: typeEditorKeys.usage(type.code),
    queryFn: () => getPermitTypeUsage(type.code),
    enabled: asks,
    staleTime: 0,
    refetchOnWindowFocus: false,
    retry: false,
  });
  const fields = usage.data?.headerFields;
  return {
    permitCount: usage.data?.instanceCount ?? 0,
    publishedUse: (code) => {
      if (!hasPublishedVersion(type)) return undefined;
      if (fields === undefined) return { permits: null };
      const found = fields.find((field) => sameCode(field.code, code));
      return found === undefined ? undefined : { permits: found.valueCount };
    },
  };
}

import { useQuery, type UseQueryResult } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import type { TemplateCard } from '@/api/types';
import { fetchTemplateCard } from './templateApi';

/**
 * Reading the template card as a QUERY (`UI-09`).
 *
 * ⛔ `templateApi.ts` gives the transport (`fetchTemplateCard`) and nothing more —
 * there is no cache key in it. Putting `useQuery` right on the page would mean that the
 * key of this card exists in exactly one expression inside a JSX file: the next
 * consumer (intent prewarming, breadcrumb, invalidation after an action) would write
 * its own — and diverge from this one unnoticed, because both would look plausible.
 *
 * ⚠ The key is DERIVED from the factory (`queryKeys.templates.all()`), not typed
 * as a string: `invalidateQueries({ queryKey: templates.all() })` must sweep the
 * card too. A domain of its own (`['templateCard', id]`) would survive such an
 * invalidation and keep showing the old name after renaming — exactly
 * the quiet disorder the factory exists against (`queryKeys.ts`).
 *
 * ⚠ The factory is deliberately not extended with a NEW method: `api/queryKeys.ts` is
 * a shared resource, while this card changes only its own files. The key shape stays
 * compatible with the domain, so moving it into the factory later is possible without changing
 * behaviour.
 */
export function templateCardKey(templateId: number): readonly unknown[] {
  return [...queryKeys.templates.all(), 'card', templateId];
}

/**
 * The template card together with the dependants counter.
 *
 * ⛔ `enabled` is not an optimization. Without it a page opened without a parameter
 * (`useParams()` empty: a direct render in the accessibility set, an error in
 * the address) would go with a request to `/api/v1/templates/NaN` and show a server
 * refusal where there is actually no question itself.
 */
export function useTemplateCard(templateId: number): UseQueryResult<TemplateCard> {
  return useQuery({
    queryKey: templateCardKey(templateId),
    queryFn: () => fetchTemplateCard(templateId),
    enabled: Number.isFinite(templateId),
  });
}

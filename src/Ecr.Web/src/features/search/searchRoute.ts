import type { SearchHit } from './api';

/**
 * Where a data search match leads (BE-19).
 *
 * ⚠ The server does not return a route — only `kind`/`id`/`code`; the client builds the address
 * by the same templates as in `app/routes.ts`:
 *   document  → `/documents/:id`
 *   template  → `/admin/templates/:id` (template card)
 *   registry  → `/admin/registries/:code/definition` (builder; the registry list
 *               leads there too, `RegistriesPage.tsx`)
 *
 * ⚠ A document is opened WITHOUT `periodKey`: a match has no period, and
 * `DocumentPage` then takes the current one — an honest default, not an invented period.
 *
 * ⛔ An unknown `kind` gives `null`, not a guess: an item that leads nowhere known is
 * worse than none. The palette does not show such matches.
 */
export function searchHitRoute(hit: SearchHit): string | null {
  switch (hit.kind) {
    case 'document':
      return `/documents/${String(hit.id)}`;
    case 'template':
      return `/admin/templates/${String(hit.id)}`;
    case 'registry':
      return `/admin/registries/${encodeURIComponent(hit.code)}/definition`;
    default:
      return null;
  }
}

/** Order of groups in the palette; also the list of known `kind`s. */
export const searchKinds = ['document', 'template', 'registry'] as const;

export type SearchKind = (typeof searchKinds)[number];

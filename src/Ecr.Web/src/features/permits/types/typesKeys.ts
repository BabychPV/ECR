/**
 * Cache keys of permit types (PM-08a). The root `['permits', 'types']` is single, so `invalidateQueries`
 * with `typesKeys.all` resets both the list and the individual types.
 */
export const typesKeys = {
  all: ['permits', 'types'] as const,
  /** The whole list of types (all pages, without filters: search and category filter — on the client). */
  list: () => ['permits', 'types', 'list'] as const,
  /** One type by code. */
  one: (code: string) => ['permits', 'types', 'one', code] as const,
};

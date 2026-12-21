/*
 * react-query keys of the permit type editor (Permits, PM-08b). The root is `['permits','types',code]`:
 * a foreign code does not mix into the key, and resetting `['permits','types']` touches both the list and all open
 * types.
 */
export const typeEditorKeys = {
  all: ['permits', 'types'] as const,
  detail: (code: string) => ['permits', 'types', code] as const,
  /** Counts per type table (PM-03b2): under the type root, so resetting `detail`/`all` touches them too. */
  usage: (code: string) => ['permits', 'types', code, 'usage'] as const,
} as const;

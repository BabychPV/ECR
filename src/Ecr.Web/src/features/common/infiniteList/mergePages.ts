/**
 * W-3 (PO decision 11.11): the pages of a cursor feed as one. Rows — consecutive, without duplicates by key (a row that moved between
 * fetches to another page does not produce two nodes with one `key`); `nextCursor` and the other fields — of the LAST
 * page, `totalCount` — of the FIRST (journals count it only on the first, `GetCellChangesHandler.cs:84`).
 */
export function mergePages<TPage extends { readonly items: readonly unknown[]; readonly totalCount: number | null }>(
  pages: readonly TPage[] | undefined,
  keyOf?: (item: TPage['items'][number]) => string | number,
): TPage | undefined {
  if (pages === undefined) return undefined;
  const first = pages[0];
  const last = pages.at(-1);
  if (first === undefined || last === undefined) return undefined;

  const all = pages.flatMap<TPage['items'][number]>((page) => page.items);
  const seen = new Set<string | number>();
  const items =
    keyOf === undefined
      ? all
      : all.filter((item) => {
          const key = keyOf(item);
          if (seen.has(key)) return false;
          seen.add(key);
          return true;
        });

  return { ...last, items, totalCount: first.totalCount } as TPage;
}

/**
 * The next cursor for `getNextPageParam`. ⚠ The same cursor as the one just read means the end: otherwise a server that returned
 * an unchanged cursor would loop the auto-fetch. `last?.` — tests of other screens mock foreign URLs with a `null` response
 * (the same protection as `CollectionRunsPanel.tsx:140-147`).
 */
export function nextCursorOf(
  last: { readonly nextCursor: string | null } | null | undefined,
  lastParam: string | null,
): string | null {
  const next = last?.nextCursor ?? null;

  return next !== null && next === lastParam ? null : next;
}

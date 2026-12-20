/**
 * Command palette items without data (UI-30): screens and shell actions.
 *
 * ⚠ Screens arrive as a ready list from `AppLayout` — the same
 * `visibleNavGroups` the menu is drawn from (UI-12 groups, the
 * `canAccessRoute` filter). The palette decides nothing about rights itself: an item that
 * is not in the menu does not appear here either, and vice versa.
 *
 * ⛔ No counters and no data the server did not return: data
 * (documents, templates, registries) is only the `GET /api/v1/search` response, and
 * the server has already narrowed it by the user's visibility scope (a hidden sheet, its
 * state and counters are neither seen nor invented by the palette).
 */

/** One menu screen — exactly the route fields the palette reads. */
export interface PaletteScreen {
  readonly path: string;
  readonly handle: { readonly labelKey: string; readonly icon?: string | undefined };
}

/** Menu group (`navGroups`) with items already filtered by rights. */
export interface PaletteScreenGroup {
  readonly id: string;
  readonly labelKey: string;
  readonly items: readonly PaletteScreen[];
}

/** Palette row of any kind; `id` is stable across redraws. */
export interface CommandItem {
  readonly id: string;
  readonly section: 'screens' | 'actions';
  readonly title: string;
  /** Secondary-text label (menu group); takes part in search. */
  readonly hint: string;
  readonly icon?: string | undefined;
  readonly run: () => void;
}

/** How many rows of one section to show when there is a query (mockup: 6). */
export const PerSectionWhileTyping = 6;

/** Query words in lower case; an empty query — an empty list. */
export function queryTokens(query: string): string[] {
  return query.trim().toLocaleLowerCase().split(/\s+/).filter((token) => token.length > 0);
}

/**
 * Rows where EVERY query word occurs (in the name or label), at most
 * `PerSectionWhileTyping` per section. An empty query — all rows as is.
 */
export function matchCommands(items: readonly CommandItem[], query: string): CommandItem[] {
  const tokens = queryTokens(query);
  if (tokens.length === 0) return [...items];

  const perSection = new Map<string, number>();
  const matched: CommandItem[] = [];

  for (const item of items) {
    const haystack = `${item.title} ${item.hint}`.toLocaleLowerCase();
    if (!tokens.every((token) => haystack.includes(token))) continue;

    const taken = perSection.get(item.section) ?? 0;
    if (taken >= PerSectionWhileTyping) continue;
    perSection.set(item.section, taken + 1);
    matched.push(item);
  }

  return matched;
}

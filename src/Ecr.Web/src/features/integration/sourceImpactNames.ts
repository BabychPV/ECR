import { listPartText } from '@/shared/ui/listPart';

/** What stands in the way of a deletion: a code and, when there is one, a detail. */
interface NamedItem {
  readonly code: string;
  readonly detail?: string | null | undefined;
}

/** How many names stand in one sentence; it says when there are more. */
const ListedNames = 20;

/** Names of the items as one sentence part; a longer list ends with how many of them are named. */
export function listOf(items: readonly NamedItem[]): string {
  const names = items
    .slice(0, ListedNames)
    .map((item) => (item.detail === null || item.detail === undefined || item.detail === '' ? item.code : `${item.code} (${item.detail})`))
    .join(', ');

  return items.length > ListedNames ? `${names}, … (${listPartText({ shown: ListedNames, total: items.length }) ?? ''})` : names;
}

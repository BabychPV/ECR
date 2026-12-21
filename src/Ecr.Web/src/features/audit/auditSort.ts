import { DefaultAuditSort, type AuditSort } from '@/features/audit/api';
import { useUrlState } from '@/shared/ui/useUrlState';

/** Columns by which the audit journals can sort (server order, `AuditSort`). */
export type AuditSortColumn = 'time' | 'user';

const Known: readonly AuditSort[] = ['ChangedAtDesc', 'ChangedAtAsc', 'UserAsc', 'UserDesc'];

/** Order from the address; an unknown value (the address is edited by hand) — the default, not an error. */
export function parseAuditSort(raw: string | null): AuditSort {
  return Known.find((k) => k === raw) ?? DefaultAuditSort;
}

/** The order by which this column is currently sorted: `asc`/`desc`; `null` — not by it. */
export function directionOf(sort: AuditSort, column: AuditSortColumn): 'asc' | 'desc' | null {
  if (column === 'time') {
    if (sort === 'ChangedAtAsc') return 'asc';
    if (sort === 'ChangedAtDesc') return 'desc';

    return null;
  }

  if (sort === 'UserAsc') return 'asc';
  if (sort === 'UserDesc') return 'desc';

  return null;
}

/**
 * Next order on a column heading click: the active column flips direction; an inactive one becomes active
 * in its natural direction — time newest first (like the default), the user first A→Z.
 */
export function nextAuditSort(sort: AuditSort, column: AuditSortColumn): AuditSort {
  const direction = directionOf(sort, column);

  if (column === 'time') return direction === 'desc' ? 'ChangedAtAsc' : 'ChangedAtDesc';

  return direction === 'asc' ? 'UserDesc' : 'UserAsc';
}

/**
 * Journal order in the address (`?sort=`): shared between tabs — a person looking «by user» does not
 * lose the choice by switching tabs, and a link passes exactly the order they see.
 * The default order is not written to the address.
 */
export function useAuditSort(): [AuditSort, (sort: AuditSort) => void] {
  const [raw, setRaw] = useUrlState('sort');
  const sort = parseAuditSort(raw);

  return [sort, (next) => setRaw(next === DefaultAuditSort ? null : next)];
}

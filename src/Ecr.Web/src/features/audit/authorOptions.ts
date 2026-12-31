import { useEffect, useMemo, useState } from 'react';
import { useQuery } from '@tanstack/react-query';
import { allUsersQuery } from '@/features/security/allUsers';
import { t } from '@/shared/i18n';
import { isHumanCellChange } from '@/features/audit/api';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { can, useSession } from '@/shared/session/useSession';
import { disambiguateNames, pickedLabel, type FilterOption } from '@/features/audit/filterOptions';

/** Author for the «By user» filter (`GET /api/v1/audit/authors`, ✎ P-1124-4): number, name; login — only for identical names (AC-7). */
type AuditAuthor = components['schemas']['AuditAuthorView'];

/** A journal row with an author — the shared shape of the cell and structure journals. */
interface AuthoredRow {
  readonly changedByUserId: number;
  readonly changedByDisplayName?: string | null | undefined;
}

/**
 * The conventional system Id in journals — jobs (`PeriodStateJob.SystemUserId`, recalculation, permits) write `0`;
 * a user with such an Id does not exist.
 */
export const SystemUserId = 0;

/**
 * PSS-24: a login attempt under a NAME that does not exist in the system (`LoginFailed`) has no author, and the author column in the journal is
 * `NOT NULL` — the server writes `-1` (`LoginAuditEventTypes.AnonymousActorId`). The entered name is in the event details.
 */
export const AnonymousUserId = -1;

/**
 * Row author name; a vanished record — an honest «user #id» (`R-18`); a system record (`0`) — «System»
 * (F13-p213 i5: auto-close showed «User #0 (no longer exists)»).
 */
export function authorName(row: AuthoredRow): string {
  if (row.changedByUserId === SystemUserId) return t('audit.systemActor');
  if (row.changedByUserId === AnonymousUserId) return t('audit.anonymousActor');
  return row.changedByDisplayName ?? t('audit.userGone', { id: row.changedByUserId });
}

/**
 * Author of a CELL change: the person's name for an edit and import, «System» — for recalculation, integration,
 * migration (`isHumanOrigin`, AN-115). Whoever launched a system change is visible in the tooltip
 * (`cellAuthorHint`) — the journal does not lose whose action it was.
 */
export function cellAuthorName(
  row: AuthoredRow & {
    readonly origin: string;
    readonly reason?: string | null | undefined;
    /** F384: the owner of the document in whose place the person worked then. */
    readonly inPlaceOfDisplayName?: string | null | undefined;
  },
): string {
  if (!isHumanCellChange(row)) return t('audit.systemAuthor');
  return row.inPlaceOfDisplayName == null
    ? authorName(row)
    : t('standIn.history', { name: authorName(row), owner: row.inPlaceOfDisplayName });
}

/** Tooltip for the cell change author: the number, and for a system change — also who launched it. */
export function cellAuthorHint(row: AuthoredRow & { readonly origin: string; readonly reason?: string | null | undefined }): string {
  const id = `#${String(row.changedByUserId)}`;
  return isHumanCellChange(row) ? id : `${authorName(row)} (${id})`;
}

/**
 * Authors for the journal filter — by select, not by number (`R-18`).
 *
 * ⛔ The «Author» field was a `NumberInput`: to narrow the journal to a person one had to
 * know their internal `UserId`. The list is from two sources: `GET /users` (only with
 * `Security.ManageUsers` — this very right opens it) and authors the
 * journal has already shown (the name came in the row itself). The selected author always stays in
 * the list — otherwise the field would show emptiness under an active filter.
 */
export function useAuthorOptions(
  items: readonly AuthoredRow[] | undefined,
  selected: number | null,
  picked: FilterOption | null = null,
): { value: string; label: string; disabled?: boolean }[] {
  const session = useSession();
  // ⛔ PSS-19c: all users (`allUsersQuery`), not the first 200 silently — the 201st author had no name in the filter.
  const users = useQuery({
    ...allUsersQuery,
    enabled: can(session.data, 'Security.ManageUsers'),
    staleTime: 5 * 60 * 1000,
  });
  /*
   * ✎ P-1124-4: authors by the right of the journal ITSELF (`Security.ViewAudit`). `GET /users` requires `Security.ManageUsers`,
   * which the built-in roles do not have — and for an auditor «By user» stood as an empty «Anyone» with no options (live screen
   * 24.11): in the security journal most rows are «System» or an anonymous login attempt, with no name in the row.
   */
  const authors = useQuery({
    queryKey: ['audit-authors'],
    queryFn: () => apiFetch<AuditAuthor[]>('/api/v1/audit/authors'),
    enabled: can(session.data, 'Security.ViewAudit'),
    staleTime: 5 * 60 * 1000,
  });

  const [seen, setSeen] = useState<ReadonlyMap<number, string>>(new Map());

  useEffect(() => {
    if (items === undefined) return;

    setSeen((previous) => {
      let next: Map<number, string> | null = null;

      for (const item of items) {
        // ✎ P-1124-4: «System» (0) and an anonymous login attempt (-1) are also filter options: they have no name in the row.
        const name =
          item.changedByUserId === SystemUserId || item.changedByUserId === AnonymousUserId
            ? authorName(item)
            : item.changedByDisplayName;
        if (name !== null && name !== undefined && previous.get(item.changedByUserId) !== name) {
          next ??= new Map(previous);
          next.set(item.changedByUserId, name);
        }
      }

      return next ?? previous;
    });
  }, [items]);

  return useMemo(() => {
    const names = new Map<number, string>(seen);

    for (const author of Array.isArray(authors.data) ? authors.data : []) {
      names.set(author.userId, authorName({ changedByUserId: author.userId, changedByDisplayName: author.displayName }));
    }

    for (const user of users.data?.items ?? []) {
      names.set(user.id, user.displayName.length > 0 ? user.displayName : user.userName);
    }

    if (selected !== null && !names.has(selected)) {
      // ✎ AC-11: a just-selected author is not shown as «User #id» while the list/journal reloads.
      names.set(selected, pickedLabel(picked, selected) ?? authorName({ changedByUserId: selected }));
    }

    // audit-filters-live D4: identical names (temporary window accounts) are told apart by login, without it — by number.
    // ✎ AC-7: the login for identical names is provided by `GET /audit/authors` itself (under `Security.ViewAudit`); the users list
    // (`Security.ManageUsers`) supplements.
    const logins = new Map<number, string>();
    for (const author of Array.isArray(authors.data) ? authors.data : []) {
      if (typeof author.login === 'string' && author.login.length > 0) logins.set(author.userId, author.login);
    }
    for (const user of users.data?.items ?? []) logins.set(user.id, user.userName);

    return [
      ...disambiguateNames(
        [...names.entries()]
          .sort((a, b) => a[1].localeCompare(b[1]))
          .map(([id, label]) => ({ value: String(id), label })),
        logins,
      ),
      // PSS-19c / L4: users were read only up to the safety limit — the last inactive item says so directly.
      // ⚠ The same as `truncatedOption` (`@/shared/ui/truncatedOption`), but as a string here: `AuditPage` is near the
      // `D-132` budget limit, and a separate shared chunk for three lines would cost the route ~0.2 KB (review L10, M3).
      ...(users.data === undefined || users.data.nextCursor === null
        ? []
        : [{ value: '__list-truncated__', label: t('common.shownSoFar', { shown: users.data.items.length }), disabled: true }]),
    ];
  }, [seen, authors.data, users.data, selected, picked]);
}

/**
 * ✎ fx-admin-polish-2 (AC-3): the screen address carries the author KEY (`?author=a-1b2c…`), not the `UserId` number (`?author=9`).
 * The key is provided by `GET /audit/authors`; without a key (old server, list not yet arrived) the number stays.
 * «System» and an anonymous login attempt are not users, their keys are constant.
 */
export function useAuthorKeys(): { idToKey: ReadonlyMap<number, string>; keyToId: ReadonlyMap<string, number> } {
  const session = useSession();
  const authors = useQuery({
    queryKey: ['audit-authors'],
    queryFn: () => apiFetch<AuditAuthor[]>('/api/v1/audit/authors'),
    enabled: can(session.data, 'Security.ViewAudit'),
    staleTime: 5 * 60 * 1000,
  });

  return useMemo(() => {
    const idToKey = new Map<number, string>([
      [SystemUserId, 'system'],
      [AnonymousUserId, 'anonymous'],
    ]);
    for (const author of Array.isArray(authors.data) ? authors.data : []) {
      if (typeof author.key === 'string' && author.key.length > 0) idToKey.set(author.userId, author.key);
    }
    return { idToKey, keyToId: new Map([...idToKey].map(([id, key]) => [key, id])) };
  }, [authors.data]);
}

const LegacyId = /^-?\d+$/;

/** Address → filter: a number is the old `?author=9` (backward compatibility), the rest is a key. */
export function parseAuthorParam(raw: string | null): { id: number | null; key: string | null } {
  if (raw === null || raw.trim().length === 0) return { id: null, key: null };
  return LegacyId.test(raw.trim()) ? { id: Number(raw.trim()), key: null } : { id: null, key: raw.trim() };
}

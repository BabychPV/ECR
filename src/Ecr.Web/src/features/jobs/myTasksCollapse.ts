import { useState } from 'react';
import { useQueryClient } from '@tanstack/react-query';
import type { CurrentUserDto } from '@/api/types';
import { MeQueryKey } from '@/shared/session/useSession';

/**
 * ✎ UAT my-tasks-collapse (human: "also add collapse to my tasks"): collapsed blocks of the "My tasks" drawer.
 *
 * ⚠ `localStorage` is only a convenience of one browser (like density in `shared/theme/preferences.ts`): the key carries the
 * user id, so that on a shared computer one person's collapsing does not hide blocks from another. Any access to the storage
 * may throw (private window, blocked site data) — then the block is simply expanded and collapses until reload.
 */
const Prefix = 'ecr.myTasks.collapsed';

/** Storage key for the block `section` of user `userId` (`null` — the profile has not been read yet). */
export function collapsedStorageKey(userId: number | null, section: string): string {
  return `${Prefix}.${userId === null ? 'anon' : String(userId)}.${section}`;
}

function readCollapsed(key: string): boolean {
  try {
    return globalThis.localStorage?.getItem(key) === '1';
  } catch {
    return false;
  }
}

function writeCollapsed(key: string, collapsed: boolean): void {
  try {
    if (collapsed) globalThis.localStorage?.setItem(key, '1');
    else globalThis.localStorage?.removeItem(key);
  } catch {
    // The storage is unavailable — the state lives only in the component's memory.
  }
}

/**
 * The "collapsed" state of a drawer block for the current user.
 *
 * ⚠ The user comes from the `/me` cache (the shell has always already read it), not from a new request: the drawer must not pull the
 * profile just for collapsing.
 */
export function useSectionCollapsed(section: string): readonly [boolean, () => void] {
  const client = useQueryClient();
  const userId = client.getQueryData<CurrentUserDto>(MeQueryKey)?.userId ?? null;
  const key = collapsedStorageKey(userId, section);
  const [state, setState] = useState(() => ({ key, collapsed: readCollapsed(key) }));
  const collapsed = state.key === key ? state.collapsed : readCollapsed(key);

  const toggle = (): void => {
    const next = !collapsed;
    writeCollapsed(key, next);
    setState({ key, collapsed: next });
  };

  return [collapsed, toggle] as const;
}

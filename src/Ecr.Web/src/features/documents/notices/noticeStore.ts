import { useEffect, useSyncExternalStore, type JSX } from 'react';

/**
 * ✎ DOCUX L7 (plan `docs/build/UX-REVIEW-document-screen.md` §3.3): document screen notices — ONE store.
 *
 * Human 26.11: banners "do not disappear, take most of the screen, it is unclear what to do". Now above the grid there is a notice
 * row (`NoticeLine`): the most important notice + "+N more"; the full content of each — in the Status tab of the inspector.
 * Published by whoever knows the fact (page, grid, sheet actions) — the store is module-level, because the grids are in a lazy chunk (`D-132`).
 *
 * Priority (lower — more important): 1 edit recovery · 2 save failure · 3 conflict · 4 submission block / unsaved
 * due to required fields, a foreign sheet state transition · 5 foreign data change · 6 row split, calculation problems ·
 * 7 month handover · 8 note (rounded, save remarks).
 *
 * ⛔ F444: what stands on the page from its opening must not share a priority with news that comes later: of two equal ones the
 * earlier is shown, and "Updated by …" stayed behind "+1 more" for everybody whom a month was handed over to.
 *
 * ⛔ `blocking` — a notice that stops the person's next action (save failure, conflict): in the row it is ALWAYS visible
 * as its own row, not behind "+N more".
 *
 * ⚠ The row exists only on the document page. A component mounted elsewhere (another screen, a unit test) has no row —
 * `useNoticeHost` then says "not accepted", and the component shows its content in place, as before.
 */
export interface Notice {
  readonly id: string;
  readonly priority: number;
  /** Stops the next action — always visible in the row. */
  readonly blocking?: boolean;
  /** Has a place of its own on the page: only in the Messages tab, never in the row. */
  readonly quiet?: boolean;
  /** ONE row (32 px) — in the row above the grid. */
  readonly render: () => JSX.Element;
  /** Full content (list, buttons) — in the Status tab; without it — the same row. */
  readonly renderFull?: () => JSX.Element;
}

const notices = new Map<string, Notice & { readonly seq: number }>();
const listeners = new Set<() => void>();
let seq = 0;
let snapshot: readonly Notice[] = [];
let lines = 0;

function notify(): void {
  for (const listener of listeners) listener();
}

function rebuild(): void {
  snapshot = [...notices.values()].sort((a, b) => a.priority - b.priority || a.seq - b.seq);
  notify();
}

export function publishNotice(notice: Notice): void {
  const known = notices.get(notice.id);
  seq += 1;
  notices.set(notice.id, { ...notice, seq: known?.seq ?? seq });
  rebuild();
}

export function withdrawNotice(id: string): void {
  if (notices.delete(id)) rebuild();
}

/** For tests: forget everything. */
export function resetNotices(): void {
  // ⚠ The row counter is not reset: it is kept by `NoticeLine` itself (mount/unmount).
  notices.clear();
  rebuild();
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

function current(): readonly Notice[] {
  return snapshot;
}

function hosted(): boolean {
  return lines > 0;
}

/** Notices by priority (the most important first), with a subscription. */
export function useNotices(): readonly Notice[] {
  return useSyncExternalStore(subscribe, current, current);
}

/** The notice row is mounted (document page) — it shows notices; called by `NoticeLine`. */
export function useRegisterNoticeLine(): void {
  useEffect(() => {
    lines += 1;
    notify();
    return () => {
      lines -= 1;
      notify();
    };
  }, []);
}

/** Whether there is a notice row that will accept a notice, with a subscription. */
export function useNoticeLineHosted(): boolean {
  return useSyncExternalStore(subscribe, hosted, hosted);
}

/**
 * Publish a notice while `notice` is not `null`, and remove it as soon as it becomes `null` or the component unmounts.
 * Published after EVERY render of the publisher: `render` sees its fresh state (no dependency list).
 */
export function usePublishNotice(id: string, notice: Omit<Notice, 'id'> | null): void {
  useEffect(() => {
    if (notice === null) withdrawNotice(id);
    else publishNotice({ id, ...notice });
  });
  useEffect(() => () => withdrawNotice(id), [id]);
}

/**
 * The same, but only when the notice row exists: returns `true` — the notice is accepted by the row (the component does not
 * draw its block); `false` — no row, the component shows the content in place, as before.
 */
export function useNoticeHost(id: string, notice: Omit<Notice, 'id'> | null): boolean {
  const host = useNoticeLineHosted();
  usePublishNotice(id, host ? notice : null);

  return host && notice !== null;
}

import type { Page, Request } from '@playwright/test';

/**
 * «The action makes no requests» on a REAL page: the page also asks the server by itself (jobs, changes, maintenance window…), and such
 * a poll may fall between the action and the check (e2e 51032219339: `GET /api/v1/jobs?mine=true…`, every ~3 s).
 *
 * The page's own polls are LEARNED, not listed: the same address is opened in another tab whose clock is moved forward, so every timer
 * fires at once, and nobody touches the filter there. Everything else seen during the action is caused by it.
 */
export interface SeenRequest {
  /** Method, path and parameter names: values such as `since=…` differ from poll to poll. */
  readonly key: string;
  readonly url: string;
  /** Number of the action it fell into; `null` — between actions. */
  readonly action: number | null;
}

export function requestKey(method: string, url: string): string {
  const { pathname, searchParams } = new URL(url);

  return `${method} ${pathname} ${[...new Set(searchParams.keys())].sort().join('&')}`.trim();
}

const isApi = (request: Request): boolean => new URL(request.url()).pathname.startsWith('/api/');

/** Records API requests; `action` is set by the test around each action. */
export function recordRequests(page: Page): { readonly seen: SeenRequest[]; action: number | null } {
  const record: { readonly seen: SeenRequest[]; action: number | null } = { seen: [], action: null };
  page.on('request', (request) => {
    if (isApi(request)) record.seen.push({ key: requestKey(request.method(), request.url()), url: `${request.method()} ${request.url()}`, action: record.action });
  });

  return record;
}

/** Longer than the slowest poll of an open document (60 s). */
const LongerThanAnyPollMs = 90_000;

/**
 * Requests an open page makes by itself: on timers, and because a person is active at all (the session's activity mark).
 * `ready` waits for the page; `touch` is any click that is not the action under test.
 */
export async function learnBackground(page: Page, url: string, ready: (tab: Page) => Promise<void>, touch: (tab: Page) => Promise<void>): Promise<ReadonlySet<string>> {
  const tab = await page.context().newPage();
  try {
    await tab.clock.install();
    await tab.goto(url);
    await ready(tab);
    await tab.waitForLoadState('networkidle');
    const { seen } = recordRequests(tab);
    for (let round = 0; round < 2; round += 1) {
      await tab.clock.fastForward(LongerThanAnyPollMs);
      await touch(tab);
      await tab.waitForLoadState('networkidle');
    }

    return new Set(seen.map((request) => request.key));
  } finally {
    await tab.close();
  }
}

/**
 * What the actions caused: every request that is not a learned poll, wherever it fell (also a delayed one, between actions), and a
 * learned one that came with nearly every action: a poll cannot keep hitting the short time of each of them.
 */
export function causedByActions(seen: readonly SeenRequest[], background: ReadonlySet<string>, actions: number): string[] {
  const withAction = (key: string): number => new Set(seen.filter((r) => r.key === key && r.action !== null).map((r) => r.action)).size;

  return seen.filter((r) => !background.has(r.key) || withAction(r.key) >= Math.max(3, Math.ceil(actions * 0.8))).map((r) => r.url);
}

import { expect, type Page, type Request } from '@playwright/test';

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
export function recordRequests(page: Page): { readonly seen: SeenRequest[]; readonly answered: Set<string>; action: number | null } {
  const record: { readonly seen: SeenRequest[]; readonly answered: Set<string>; action: number | null } = { seen: [], answered: new Set(), action: null };
  const answer = (request: Request): void => { if (isApi(request)) record.answered.add(requestKey(request.method(), request.url())); };
  page.on('requestfinished', answer);
  page.on('requestfailed', answer);
  page.on('request', (request) => {
    if (isApi(request)) record.seen.push({ key: requestKey(request.method(), request.url()), url: `${request.method()} ${request.url()}`, action: record.action });
  });

  return record;
}

/** Longer than the slowest poll of an open document (60 s). */
const LongerThanAnyPollMs = 90_000;

export interface OwnRequests {
  /** What the page asks for once, while it opens (some of it well after the grid is on the screen). */
  readonly firstLoad: ReadonlySet<string>;
  /** What it goes on asking for: timers, and the session's activity mark because a person is active at all. */
  readonly background: ReadonlySet<string>;
}

/**
 * Learns both in another tab. The first turn of the clock belongs to the OPENING of the page: a load that starts late fires there,
 * and it is not a poll. Only what comes again in the turns after it is one. (`GET …/required-inputs` came 28 ms after the first Apply,
 * its first and only load, e2e 51038083391: taken for a poll, it would hide a real reload caused by the filter.)
 * `ready` waits for the page; `touch` is any click that is not the action under test.
 */
export async function learnOwnRequests(page: Page, url: string, ready: (tab: Page) => Promise<void>, touch: (tab: Page) => Promise<void>): Promise<OwnRequests> {
  const tab = await page.context().newPage();
  try {
    await tab.clock.install();
    const record = recordRequests(tab);
    const turn = async (): Promise<void> => {
      await tab.clock.fastForward(LongerThanAnyPollMs);
      await tab.waitForLoadState('networkidle');
    };
    await tab.goto(url);
    await ready(tab);
    await tab.waitForLoadState('networkidle');
    await turn();
    const opened = record.seen.length;
    // The activity mark is sent a moment after the click, so the turn that follows shows it.
    await touch(tab);
    await turn();
    await touch(tab);
    await turn();

    const background = new Set(record.seen.slice(opened).map((request) => request.key));

    return { background, firstLoad: new Set(record.seen.slice(0, opened).map((request) => request.key).filter((key) => key.startsWith('GET ') && !background.has(key))) };
  } finally {
    await tab.close();
  }
}

/** The page has finished opening: everything it asks for once has been asked for and answered. A failure names what is missing. */
export async function waitForFirstLoad(record: { readonly answered: ReadonlySet<string> }, own: OwnRequests): Promise<void> {
  await expect
    .poll(() => [...own.firstLoad].filter((key) => !record.answered.has(key)), { message: 'the page has not finished its first load', timeout: 60_000 })
    .toEqual([]);
}

/**
 * What the actions caused: every request that is not a learned poll, wherever it fell (also a delayed one, between actions), and a
 * learned one that came with nearly every action: a poll cannot keep hitting the short time of each of them.
 */
export function causedByActions(seen: readonly SeenRequest[], background: ReadonlySet<string>, actions: number): string[] {
  const withAction = (key: string): number => new Set(seen.filter((r) => r.key === key && r.action !== null).map((r) => r.action)).size;

  return seen.filter((r) => !background.has(r.key) || withAction(r.key) >= Math.max(3, Math.ceil(actions * 0.8))).map((r) => r.url);
}

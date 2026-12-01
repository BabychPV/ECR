import { useQuery, useQueryClient, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch, apiFetchIfChanged, BACKGROUND_HEADER, EcrApiError, type Conditional } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { chatKey, chatParams, sheetCodeOf, tableCodeOf } from './chatKey';
import type {
  DiscussionMessage,
  DiscussionPage,
  DiscussionSummary,
  EditMessageRequest,
  MarkReadRequest,
  MentionCandidate,
  MentionTasks,
  PostMessageRequest,
} from './types';

/*
 * ⛔ Addresses are LITERALS in the call itself (a template string with `${…}`), and the method is a literal
 * `method: '…'` next to it: `EndpointCoverageTests` reads the code with a regular expression and does not see
 * addresses assembled by helpers. The schema conformity of every call (method, path, body) is guarded by
 * `__tests__/api.contract.test.ts`.
 */

/*
 * ✎ P-1129-ACCESS (portion 6): `tableCode` of every call below is a `tableRef` (`КОД` or `КОД@АРКУШ`): the path takes the
 * code, the sheet travels as `?sheetCode=`.
 */

/** The server caps `limit` at 100. */
export const PollPageSize = 100;

/** First page and "load older" step. */
export const MessagesPageSize = 50;

/** Poll interval while the panel is open and the tab is visible (LIVE-REFRESH A2: 10 s). */
export const DiscussionPollMs = 10_000;

/**
 * Poll interval of the summary (header button + badges in table titles) while the tab is visible (LIVE-REFRESH A1:
 * 30 s). An unchanged summary is a `304` without a body (one indexed command on the server).
 */
export const SummaryPollMs = 30_000;

/**
 * Upper bound of the random addition to a poll interval (AN-155c). Five clients polling on the same beat gave a burst
 * on the server (p95 1.9 s on the Land copy); a 0-3 s spread breaks the beat without changing what the user sees.
 */
export const PollJitterMs = 3_000;

/** `base` plus a random `0..PollJitterMs` (AN-155c); `random` is injectable for tests. */
export function withJitter(base: number, random: () => number = Math.random): number {
  return base + Math.floor(Math.min(Math.max(random(), 0), 0.999_999) * PollJitterMs);
}

/** Body limit of the server (`TableDiscussionMessage.MaxBodyLength`). */
export const MaxBodyLength = 4000;

/** Shortest mention query (server: `q` ≥ 2). */
export const MinMentionQuery = 2;

/** Candidates the server returns at most. */
export const MaxMentionCandidates = 20;

export interface MessagesQuery {
  readonly before?: number;
  readonly after?: number;
  readonly limit?: number;
  /** `null`/absent — all periods. */
  readonly periodKey?: number | null;
  /** TC02: chat of a sheet copy; null/absent — the original. */
  readonly sheetCopyId?: number | null;
}

function queryString(ref: string, query: MessagesQuery): string {
  const params = new URLSearchParams();
  const sheet = sheetCodeOf(ref);
  if (sheet !== null) params.set('sheetCode', sheet);
  if (query.before !== undefined) params.set('before', String(query.before));
  if (query.after !== undefined) params.set('after', String(query.after));
  if (query.limit !== undefined) params.set('limit', String(query.limit));
  if (query.periodKey !== undefined && query.periodKey !== null) params.set('periodKey', String(query.periodKey));
  if (query.sheetCopyId !== undefined && query.sheetCopyId !== null) params.set('sheetCopyId', String(query.sheetCopyId));

  return params.toString();
}

/** Summary; `etag` of the previous answer makes the poll cheap: `null` result is `304` ("nothing changed"). */
export function getDiscussionSummary(
  documentId: number,
  etag: string | null,
): Promise<Conditional<DiscussionSummary> | null> {
  return apiFetchIfChanged<DiscussionSummary>(`/api/v1/documents/${String(documentId)}/discussions/summary`, etag);
}

/** ETag of each summary body held in the cache: the next poll sends it as `If-None-Match`. */
const summaryEtags = new WeakMap<DiscussionSummary, string>();

/**
 * One poll of the summary against what the cache already holds: `304` keeps the SAME object (no re-render of the
 * button and the badges), `200` replaces it.
 *
 * ⚠ `If-None-Match` only when the cache holds the body that ETag belongs to: a `304` without a body to keep would
 * leave the button with nothing.
 */
export async function pollDiscussionSummary(
  documentId: number,
  previous: DiscussionSummary | undefined,
): Promise<DiscussionSummary> {
  const etag = previous === undefined ? null : (summaryEtags.get(previous) ?? null);
  const result = await getDiscussionSummary(documentId, etag);

  if (result === null) {
    if (previous !== undefined) return previous;
    // Not reachable without an ETag; a proxy that answers 304 to a plain GET gets one honest retry.
    const fresh = await getDiscussionSummary(documentId, null);
    if (fresh === null) throw new Error('summary: 304 without a cached body');

    return remember(fresh);
  }

  return remember(result);
}

function remember(result: Conditional<DiscussionSummary>): DiscussionSummary {
  if (result.etag !== null && typeof result.body === 'object' && result.body !== null) {
    summaryEtags.set(result.body, result.etag);
  }

  return result.body;
}

/**
 * A page of messages. `etag` of the previous answer makes the poll cheap: `null` result is `304` ("nothing changed").
 */
export function getMessages(
  documentId: number,
  tableCode: string,
  query: MessagesQuery,
  etag: string | null,
): Promise<Conditional<DiscussionPage> | null> {
  return apiFetchIfChanged<DiscussionPage>(
    `/api/v1/documents/${String(documentId)}/tables/${encodeURIComponent(tableCodeOf(tableCode))}/messages?${queryString(tableCode, query)}`,
    etag,
  );
}

/** `201` for a new message, `200` for a retry of the same `clientMessageId` (the existing message comes back). */
export function postMessage(
  documentId: number,
  tableCode: string,
  request: PostMessageRequest,
  sheetCopyId: number | null = null,
): Promise<DiscussionMessage> {
  return apiFetch<DiscussionMessage>(
    `/api/v1/documents/${String(documentId)}/tables/${encodeURIComponent(tableCodeOf(tableCode))}/messages?${chatParams(tableCode, sheetCopyId)}`,
    { method: 'POST', body: JSON.stringify(request) },
  );
}

export function editMessage(
  documentId: number,
  tableCode: string,
  messageId: number,
  request: EditMessageRequest,
  sheetCopyId: number | null = null,
): Promise<DiscussionMessage> {
  return apiFetch<DiscussionMessage>(
    `/api/v1/documents/${String(documentId)}/tables/${encodeURIComponent(tableCodeOf(tableCode))}/messages/${String(messageId)}?${chatParams(tableCode, sheetCopyId)}`,
    { method: 'PATCH', body: JSON.stringify(request) },
  );
}

/** Soft delete; a repeat is `204` too. */
export function deleteMessage(
  documentId: number,
  tableCode: string,
  messageId: number,
  sheetCopyId: number | null = null,
): Promise<void> {
  return apiFetch<void>(
    `/api/v1/documents/${String(documentId)}/tables/${encodeURIComponent(tableCodeOf(tableCode))}/messages/${String(messageId)}?${chatParams(tableCode, sheetCopyId)}`,
    { method: 'DELETE' },
  );
}

/** The server clamps the threshold to the highest id the user can see. */
export function markRead(
  documentId: number,
  tableCode: string,
  lastReadMessageId: number,
  sheetCopyId: number | null = null,
): Promise<void> {
  const body: MarkReadRequest = { lastReadMessageId };

  return apiFetch<void>(`/api/v1/documents/${String(documentId)}/tables/${encodeURIComponent(tableCodeOf(tableCode))}/read?${chatParams(tableCode, sheetCopyId)}`, {
    method: 'PUT',
    body: JSON.stringify(body),
    // D-471: позначка «прочитано» йде й тоді, коли нові повідомлення приїхали опитуванням — не дія людини.
    headers: { [BACKGROUND_HEADER]: '1' },
  });
}

export function getMentionCandidates(
  documentId: number,
  tableCode: string,
  periodKey: number,
  q: string,
  sheetCopyId: number | null = null,
): Promise<readonly MentionCandidate[]> {
  return apiFetch<readonly MentionCandidate[]>(
    `/api/v1/documents/${String(documentId)}/tables/${encodeURIComponent(tableCodeOf(tableCode))}/mention-candidates?q=${encodeURIComponent(q)}&periodKey=${String(periodKey)}&${chatParams(tableCode, sheetCopyId)}`,
  );
}

export function getMentionTasks(limit: number): Promise<MentionTasks> {
  return apiFetch<MentionTasks>(`/api/v1/me/table-discussion-mentions?limit=${String(limit)}`);
}

/** How many mentions My tasks asks for. */
export const MentionTasksLimit = 20;

/**
 * Counters of every table of the document that has messages. ⚠ A failure is NOT a page error: the chat is an
 * accessory of the document, so the button and the badges simply do not appear (hidden document/table = `404`,
 * a server that does not know the route = `404`/`500`).
 */
export function useDiscussionSummary(documentId: number, enabled = true): UseQueryResult<DiscussionSummary> {
  const client = useQueryClient();

  return useQuery({
    queryKey: queryKeys.tableChat.summary(documentId),
    queryFn: () =>
      pollDiscussionSummary(
        documentId,
        client.getQueryData<DiscussionSummary>(queryKeys.tableChat.summary(documentId)),
      ),
    enabled,
    retry: false,
    staleTime: SummaryPollMs,
    /*
     * LIVE-REFRESH A1: a message by somebody else shows on the button/badges within 30 s. ⛔ ONE query for the page:
     * the badges in table titles read what the button published (`chatStore`), so there is no second poller.
     * TanStack does not fire the interval while the tab is hidden (`refetchIntervalInBackground` is off); coming
     * back to the tab asks at once ('always': the 304 makes it cheap).
     */
    // AN-155c: a fresh 0-3 s addition on every cycle, so tabs opened together do not stay in step.
    refetchInterval: () => withJitter(SummaryPollMs),
    refetchOnWindowFocus: 'always',
    // A 304 returns the same object; a 200 is a new body anyway — nothing to share structurally.
    structuralSharing: false,
  });
}

/** Unread mentions of the current user (the "mentions" block of My tasks). */
export function useMentionTasks(opened: boolean): UseQueryResult<MentionTasks> {
  return useQuery({
    queryKey: queryKeys.tableChat.mentions(),
    queryFn: () => getMentionTasks(MentionTasksLimit),
    enabled: opened,
    retry: false,
    staleTime: 0,
    // LIVE-REFRESH A3: a new @mention shows in the open My tasks within the summary interval (≤ 60 s by the plan).
    refetchInterval: opened ? () => withJitter(SummaryPollMs) : false,
  });
}

/** Candidates for `@`: people who can see the table; the query is idle below `MinMentionQuery` characters. */
export function useMentionCandidates(
  documentId: number,
  tableCode: string,
  periodKey: number,
  query: string,
  sheetCopyId: number | null = null,
): UseQueryResult<readonly MentionCandidate[]> {
  const trimmed = query.trim();

  return useQuery({
    // TC02: the key carries the copy (a copy and its original share `tableCode`, but not the people who see them).
    queryKey: queryKeys.tableChat.candidates(documentId, chatKey(tableCode, sheetCopyId), periodKey, trimmed),
    queryFn: () => getMentionCandidates(documentId, tableCode, periodKey, trimmed, sheetCopyId),
    enabled: trimmed.length >= MinMentionQuery,
    retry: false,
    staleTime: 60_000,
  });
}

/** `404`/`403` of a chat route: there is no chat for this user (hidden table/document). */
export function isChatUnavailable(error: unknown): boolean {
  return error instanceof EcrApiError && (error.problem.status === 404 || error.problem.status === 403);
}

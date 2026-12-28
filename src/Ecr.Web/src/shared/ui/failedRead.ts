import { useContext } from 'react';
import { QueryClientContext } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';

/** What is needed of a query to join it with others on one page. */
export interface Read {
  readonly error: unknown;
  readonly data: unknown;
  readonly dataUpdatedAt: number;
}

/**
 * The server is ill or unreachable now, so the former answer is still the best one known. Any other refusal (401, 403, 404, 400...) is an
 * answer about this person or this thing: what was read before must not stay on the screen.
 */
export function mayPass(error: unknown): boolean {
  if (!(error instanceof EcrApiError)) return true;
  const { status } = error.problem;

  return status >= 500 || status === 408 || status === 429;
}

/**
 * F322: a new reading failed, but the page has the former answer: since when that answer is (ms). `null` - the error takes the place of the
 * content.
 *
 * ⛔ The query is found by its error, not by the `data` of the caller: `data={query.data?.items ?? []}` is there also when nothing was ever
 * read, and an empty list under a failed request is exactly `A7-04`. An error that belongs to no known query replaces the content.
 * ⚠ A query whose function reads through another one (`client.fetchQuery`) shares its error, and the inner one may be found: such a caller
 * must give `data` as `undefined` when nothing was read.
 */
export function useShownSince(error: unknown): number | null {
  const client = useContext(QueryClientContext);
  if (client === undefined || error === null || error === undefined || !mayPass(error)) return null;

  const read = client.getQueryCache().getAll().find((query) => query.state.error === error);

  return read === undefined || read.state.data === undefined ? null : read.state.dataUpdatedAt;
}

/**
 * The one error of several queries that a page needs together. ⛔ Not `a.error ?? b.error`: there a passing failure of the first hides that
 * the second was never read or was refused. Such a failure comes first; among the passing ones - that of the oldest data.
 */
export function joinedError(...reads: readonly Read[]): unknown {
  const failed = reads.filter((read) => read.error !== null);
  const lasting = failed.find((read) => read.data === undefined || !mayPass(read.error));
  const oldest = failed.sort((a, b) => a.dataUpdatedAt - b.dataUpdatedAt)[0];

  return (lasting ?? oldest)?.error ?? null;
}

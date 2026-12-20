import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import type { UseQueryResult } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import { useDataSearch, type SearchHit } from './api';

/**
 * Palette search with a polite reaction to the server rate limit (BE-19).
 *
 * The server allows 30 requests per 10 s per user; beyond that — `429` with code
 * `ECR-REQ-0429` and `Retry-After`. This is not a failure in the sense of «something is broken»: the limit
 * passes by itself, so the palette waits the given time and repeats the CURRENT field text.
 *
 * ⛔ During the wait there are no requests at all: the request key is frozen on the text
 * that gave the `429`, and typing new characters does not touch the network. After the wait exactly
 * one request goes — with the current text.
 *
 * ⛔ The retry is not endless: `SearchRateLimitMaxInARow` `429` refusals in a row
 * (an automatic chain) — and then an ordinary refusal via `ErrorAlert`.
 */

/** Rate-limit refusal code — the same as `ErrorCodes.TooManyRequests` on the server. */
const SearchRateLimitCode = 'ECR-REQ-0429';

/** Wait time if the server did not send (or sent an unparsable) `Retry-After`. */
const SearchRetryDefaultSeconds = 2;

/** How many `429`s in a row in a chain of automatic retries — and then an ordinary refusal. */
const SearchRateLimitMaxInARow = 3;

/** Wait time if the refusal is exactly the search rate limit; otherwise `null`. */
function rateLimitWaitSeconds(error: unknown): number | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== SearchRateLimitCode) return null;

  return error.problem.retryAfterSeconds ?? SearchRetryDefaultSeconds;
}

interface RateLimitedSearch {
  readonly search: UseQueryResult<SearchHit[]>;
  /** Seconds until the retry while the wait lasts; otherwise `null`. */
  readonly waitSeconds: number | null;
  /** A refusal to show with an ordinary `ErrorAlert` (any except the expected limit). */
  readonly failed: boolean;
  /** Retry from `ErrorAlert`: a user action starts a new chain. */
  readonly retry: () => void;
}

interface Hold {
  readonly term: string;
  readonly seconds: number;
}

/** Text released after the wait is valid until `debounced` changes. */
interface Released {
  readonly term: string;
  readonly from: string;
}

/**
 * @param opened  whether the palette is open: closed — no requests, no timer;
 * @param text    current field text (the one we repeat after the wait);
 * @param debounced text after the typing delay.
 */
export function useRateLimitedSearch(opened: boolean, text: string, debounced: string): RateLimitedSearch {
  const [hold, setHold] = useState<Hold | null>(null);
  const [released, setReleased] = useState<Released | null>(null);
  const [exhaustedAt, setExhaustedAt] = useState<string | null>(null);

  const settled = released !== null && released.from === debounced ? released.term : debounced;
  const term = !opened ? '' : hold !== null ? hold.term : settled.trim();

  const search = useDataSearch(term);

  const timer = useRef<ReturnType<typeof setTimeout> | null>(null);
  const strikes = useRef(0);
  const retrying = useRef(false);
  const handledAt = useRef('');

  // Latest values for the timer callback: it outlives the render that set it.
  const latest = useRef({ text, debounced, refetch: search.refetch });
  latest.current = { text, debounced, refetch: search.refetch };

  const cancel = useCallback((): void => {
    if (timer.current !== null) clearTimeout(timer.current);
    timer.current = null;
  }, []);

  // Closed — the timer is cancelled, the state is reset; after closing there are no requests.
  useEffect(() => {
    if (opened) return;

    cancel();
    strikes.current = 0;
    retrying.current = false;
    setHold(null);
    setReleased(null);
    setExhaustedAt(null);
  }, [opened, cancel]);

  useEffect(() => cancel, [cancel]);

  const limitedSeconds = search.isError ? rateLimitWaitSeconds(search.error) : null;
  // One specific refusal: the same time for different keys — different refusals.
  const errorKey = `${term}@${String(search.errorUpdatedAt)}`;

  // ⚠ Layout effect: the decision «wait or show the refusal» must fall BEFORE
  // painting, otherwise the third `429` would flash the wait line.
  useLayoutEffect(() => {
    if (!opened) return;

    if (limitedSeconds === null) {
      // Success or another refusal breaks the chain.
      if (search.isSuccess || search.isError) {
        strikes.current = 0;
        retrying.current = false;
      }
      return;
    }

    if (handledAt.current === errorKey) return;
    handledAt.current = errorKey;

    strikes.current = retrying.current ? strikes.current + 1 : 1;
    retrying.current = false;

    if (strikes.current >= SearchRateLimitMaxInARow) {
      setExhaustedAt(errorKey);
      return;
    }

    const frozen = term;
    setHold({ term: frozen, seconds: limitedSeconds });

    // One wait at a time.
    cancel();
    timer.current = setTimeout(() => {
      timer.current = null;
      const current = latest.current.text.trim();

      retrying.current = true;
      setHold(null);
      setReleased({ term: current, from: latest.current.debounced });

      // The same text — the key will not change, so the retry is explicit. A different text —
      // a new key itself gives exactly one request.
      if (current === frozen) void latest.current.refetch();
    }, limitedSeconds * 1000);
  }, [opened, limitedSeconds, search.isSuccess, search.isError, errorKey, term, cancel]);

  const exhausted = exhaustedAt !== null && exhaustedAt === errorKey;

  const retry = useCallback((): void => {
    strikes.current = 0;
    retrying.current = false;
    setExhaustedAt(null);
    void latest.current.refetch();
  }, []);

  return {
    search,
    // ⚠ Without `hold` but with a `429` refusal — this is either a frame before the layout effect, or
    // the retry is already on the network (then loading is shown, not «will retry in»).
    waitSeconds:
      hold !== null
        ? hold.seconds
        : limitedSeconds !== null && !exhausted && !search.isFetching
          ? limitedSeconds
          : null,
    failed: search.isError && (limitedSeconds === null || exhausted),
    retry,
  };
}

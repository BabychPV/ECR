import { keepPreviousData, useQuery, type UseQueryResult } from '@tanstack/react-query';
import { useEffect, useRef, useState } from 'react';
import { EcrApiError } from '@/api/client';
import { validateMethodologyScript } from './api';
import { scriptKeys } from './scriptQueryKeys';
import type { ScriptValidationDto } from './types';

/**
 * Live validation of the script text (`POST …/script/validate`) with a calm reaction to the server rate limit (PSS-21).
 *
 * The server allows 120 validations per minute per user, beyond that `429 ECR-REQ-0429` with `Retry-After`. This is not
 * a text error or a failure: the limit passes by itself. So validation PAUSES for the stated time (the editor status line
 * says "validation paused, retry in N s"), then validates the CURRENT text by itself.
 *
 * ⛔ During the pause there are no requests at all (`enabled: false`): typing new characters does not touch the network, otherwise every pause
 * in typing would produce another `429` and the pause would never end. After the pause, exactly one request with the current text.
 *
 * ⚠ The time is shown as a single number, without a per-second countdown: the status line is `aria-live`, and a countdown would be read
 * by the screen reader every second.
 */

/** Rate-limit refusal code: the same as `ErrorCodes.TooManyRequests` on the server. */
export const ScriptCheckRateLimitCode = 'ECR-REQ-0429';

/** Pause if the server did not send (or sent an unparsable) `Retry-After`. */
export const ScriptCheckRetryDefaultSeconds = 5;

/** How many seconds to wait if the refusal is exactly the rate limit; otherwise `null`. */
export function scriptCheckPauseSeconds(error: unknown): number | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== ScriptCheckRateLimitCode) return null;

  const advised = error.problem.retryAfterSeconds;
  return advised !== undefined && advised > 0 ? advised : ScriptCheckRetryDefaultSeconds;
}

export interface ScriptValidation {
  readonly validation: UseQueryResult<ScriptValidationDto>;
  /** Pause seconds after `429` while it lasts; otherwise `null`. */
  readonly pausedSeconds: number | null;
}

/**
 * @param methodologyId the methodology;
 * @param versionId the version;
 * @param text text after the typing delay: exactly what we validate;
 * @param enabled whether to validate at all (text loaded, version is a script, text not empty).
 */
export function useScriptValidation(
  methodologyId: number,
  versionId: number,
  text: string,
  enabled: boolean,
): ScriptValidation {
  const [pause, setPause] = useState<number | null>(null);

  const validation = useQuery({
    queryKey: scriptKeys.validation(versionId, text),
    queryFn: ({ signal }) => validateMethodologyScript(methodologyId, versionId, { text }, signal),
    enabled: enabled && pause === null,
    placeholderData: keepPreviousData,
    gcTime: 0,
    staleTime: Infinity,
    retry: false,
  });

  const seconds = validation.isError ? scriptCheckPauseSeconds(validation.error) : null;
  const handledAt = useRef(0);

  // One specific refusal is one pause (the same `errorUpdatedAt` does not start a new one after the pause).
  useEffect(() => {
    if (seconds === null || handledAt.current === validation.errorUpdatedAt) return;

    handledAt.current = validation.errorUpdatedAt;
    setPause(seconds);
  }, [seconds, validation.errorUpdatedAt]);

  // After the pause the request is allowed again: the same key without data, react-query refetches by itself, and a new key even more so.
  useEffect(() => {
    if (pause === null) return undefined;

    const timer = setTimeout(() => {
      setPause(null);
    }, pause * 1000);
    return () => {
      clearTimeout(timer);
    };
  }, [pause]);

  return { validation, pausedSeconds: pause };
}

import type { JSX } from 'react';
import { ErrorAlert } from './ErrorAlert';
import { NotReadAgain } from './NotReadAgain';
import { joinedError, mayPass, type Read } from './failedRead';

interface KeptRead {
  /** The error in place of the content: nothing was read, or the server refused. */
  readonly lost: JSX.Element | null;
  /** The line above the former content, which stays together with what was typed into it. */
  readonly notice: JSX.Element | null;
}

/**
 * F322 for a part that draws its states itself, without `AsyncBoundary`: `if (lost !== null) return lost;`, then the content under `notice`.
 *
 * ⛔ The content must stand in the same place of the tree with and without the notice (`<>{notice}<Form /></>`): otherwise React mounts it
 * anew and the typed text is gone after all.
 */
export function keptRead(...reads: readonly (Read & { readonly refetch: () => unknown })[]): KeptRead {
  const error = joinedError(...reads);
  const failed = reads.find((read) => read.error === error);
  if (error === null || failed === undefined) return { lost: null, notice: null };

  const retry = (): void => {
    for (const read of reads) if (read.error !== null) void read.refetch();
  };

  return failed.data === undefined || !mayPass(error)
    ? { lost: <ErrorAlert error={error} onRetry={retry} />, notice: null }
    : { lost: null, notice: <NotReadAgain error={error} since={failed.dataUpdatedAt} onRetry={retry} /> };
}

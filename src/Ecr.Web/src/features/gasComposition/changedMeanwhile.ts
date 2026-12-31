import { useQueryClient } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { getStream, type GasStreamDetail } from './api';

/** The server refused the change: someone else changed the same stream, case or composition after it was opened here (F418). */
export function isChangedMeanwhile(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.status === 409 && error.problem.errorCode === 'ECR-REG-4093';
}

/** Someone else deleted the stream, case or composition while it was open here (F418). */
function isGone(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.status === 404 && error.problem.errorCode === 'ECR-REG-0404';
}

/** `true` — the record is deleted (the message says so): the form is closed and the list is read again, so the page no longer offers it. */
export function useCloseIfGone(): (error: unknown, close: () => void) => boolean {
  const queryClient = useQueryClient();
  return (error, close) => {
    if (!isGone(error)) return false;
    close();
    void queryClient.invalidateQueries({ queryKey: queryKeys.gasComposition.all() });
    return true;
  };
}

/** Reads the stream again for everything on the page; `null` — it could not be read, so what is on the screen stays as it was. */
export function useRereadStream(): (id: number) => Promise<GasStreamDetail | null> {
  const queryClient = useQueryClient();
  return (id) =>
    queryClient
      .fetchQuery({ queryKey: queryKeys.gasComposition.stream(id), queryFn: () => getStream(id), staleTime: 0 })
      .catch(() => null);
}

/**
 * What the form shows after a refusal: a field the person did not touch takes the value stored now, a typed one stays. `both` — fields changed by
 * the person and by someone else to different values: the form names what is stored now, because the next save writes over it.
 */
export function mergeTyped(
  opened: Readonly<Record<string, string>>,
  typed: Readonly<Record<string, string>>,
  now: Readonly<Record<string, string>>,
): { readonly values: Record<string, string>; readonly both: readonly string[] } {
  const values: Record<string, string> = {};
  const both: string[] = [];
  for (const key of new Set([...Object.keys(opened), ...Object.keys(typed), ...Object.keys(now)])) {
    const [was, mine, theirs] = [opened[key] ?? '', typed[key] ?? '', now[key] ?? ''];
    values[key] = mine === was ? theirs : mine;
    if (mine !== was && theirs !== was && mine !== theirs) both.push(key);
  }
  return { values, both };
}

import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { joinedError } from '@/shared/ui/failedRead';
import { templatesListQuery } from '@/features/templates/templateQueries';
import type { TemplateVersionsForTemplate, TemplateVersionSummary } from '@/api/types';
import { listPermitBindings } from '../api/bindingsApi';
import {
  buildScanPlan,
  collectOutcome,
  ScanConcurrency,
  type ScanOutcome,
  type ScanPlan,
  type ScanResult,
  type ScanSource,
} from './scanModel';

/** For how many seconds the response about version bindings is considered fresh: returning to the screen does not re-read everything. */
const ScanStaleMs = 30_000;

/** Cache key of the bindings of one version. */
export const scanKey = (versionId: number) => ['permits', 'bindingsScan', versionId] as const;

/** Batch reading of template versions: the same request and key as in the `/admin/templates` list. */
export function fetchVersionsBatch(templateIds: readonly number[]): Promise<readonly TemplateVersionsForTemplate[]> {
  const idsQuery = templateIds.map((id) => `ids=${String(id)}`).join('&');

  return apiFetch<readonly TemplateVersionsForTemplate[]>(`/api/v1/templates/versions?${idsQuery}`);
}

export interface BindingsScan {
  /** Templates or their versions are still loading (first stage). */
  readonly planning: boolean;
  /** Error of the first stage (the list of templates or of their versions) - it cannot be shown at row level. */
  readonly planError: unknown;
  readonly plan: ScanPlan | undefined;
  readonly outcome: ScanOutcome;
  /**
   * The template list is incomplete (there is a `nextCursor`): `templatesListQuery` reads all pages and stops only at
   * the safeguard (`fetchAllPages`, 10 000) — then the scan covers what was read, and the screen says so.
   */
  readonly templatesTruncated: boolean;
  /** Retry reading the versions that failed. */
  readonly retryFailed: () => void;
  /** Retry the first stage. */
  readonly retryPlan: () => void;
}

/**
 * Collects bindings from all versions of all templates (PSS-19c: before — only the first 100).
 *
 * ⚠ Concurrency is limited by `ScanConcurrency`: a pool of a fixed number of "workers" takes the next version
 * as soon as the previous one answered, so the page never holds more than 4 requests in flight, however many
 * templates there are. An error of one version stays in its result and does not stop the rest.
 * ⚠ Responses are cached via `fetchQuery` (key — version): re-entering within `staleTime` does not hit the network.
 */
export function useBindingsScan(enabled: boolean, limit: number): BindingsScan {
  const client = useQueryClient();

  const templates = useQuery({ ...templatesListQuery, enabled });
  const templateIds = useMemo(() => (templates.data?.items ?? []).map((template) => template.id), [templates.data]);
  const versions = useQuery({
    queryKey: queryKeys.templates.versionsBatch(templateIds),
    queryFn: () => fetchVersionsBatch(templateIds),
    enabled: enabled && templateIds.length > 0,
  });

  const plan = useMemo<ScanPlan | undefined>(() => {
    if (templates.data === undefined) return undefined;
    if (templates.data.items.length > 0 && versions.data === undefined) return undefined;

    const byTemplate = new Map<number, readonly TemplateVersionSummary[]>(
      (versions.data ?? []).map((entry) => [entry.templateId, entry.versions]),
    );

    return buildScanPlan(templates.data.items, byTemplate, limit);
  }, [templates.data, versions.data, limit]);

  const [results, setResults] = useState<ReadonlyMap<string, ScanResult>>(new Map());
  // Versions the pool has already taken into work (so as not to read twice when the batch changes); written only in the effect and handler.
  const claimed = useRef(new Set<string>());
  const [round, setRound] = useState(0);

  const sources = plan?.sources;
  useEffect(() => {
    if (sources === undefined) return undefined;

    let cancelled = false;
    const todo: ScanSource[] = sources.filter((source) => !claimed.current.has(source.key));
    let next = 0;

    async function worker(): Promise<void> {
      while (!cancelled) {
        const source = todo[next];
        next += 1;
        if (source === undefined) return;

        claimed.current.add(source.key);
        let result: ScanResult;
        try {
          const data = await client.fetchQuery({
            queryKey: scanKey(source.versionId),
            queryFn: () => listPermitBindings(source.versionId),
            staleTime: ScanStaleMs,
          });
          result = { status: 'success', data };
        } catch (error) {
          result = { status: 'error', error };
        }

        // The result is put even after cancellation: the version is already taken into work, and a new run will not repeat it.
        setResults((previous) => new Map(previous).set(source.key, result));
      }
    }

    void Promise.all(Array.from({ length: Math.min(ScanConcurrency, todo.length) }, () => worker()));

    return () => {
      cancelled = true;
    };
  }, [sources, client, round]);

  const outcome = useMemo(() => collectOutcome(sources ?? [], results), [sources, results]);

  const retryFailed = useCallback(() => {
    const failedKeys = [...results].filter(([, result]) => result.status === 'error').map(([key]) => key);
    for (const key of failedKeys) {
      claimed.current.delete(key);
      client.removeQueries({ queryKey: scanKey(Number(key)) });
    }
    setResults((previous) => {
      const copy = new Map(previous);
      for (const key of failedKeys) copy.delete(key);

      return copy;
    });
    setRound((value) => value + 1);
  }, [results, client]);

  const retryPlan = useCallback(() => {
    void templates.refetch();
    void versions.refetch();
  }, [templates, versions]);

  const planError = joinedError(templates, versions);

  return {
    planning: enabled && plan === undefined && planError === null,
    planError,
    plan,
    outcome,
    templatesTruncated: templates.data?.nextCursor != null,
    retryFailed,
    retryPlan,
  };
}

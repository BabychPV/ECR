/**
 * Queue text for a job in the `Queued` state (PERF-recalc-scope): position and APPROXIMATE start time.
 * The server returns `queuePosition` (1 = next) and `estimatedStartAt` (UTC ISO; estimated from the median of steps).
 */
import { t } from '@/shared/i18n';

export interface QueueInfo {
  readonly queuePosition?: number | null | undefined;
  readonly estimatedStartAt?: string | null | undefined;
}

const SoonMs = 30_000;
const MinuteMs = 60_000;

/** Key and parameters of the expected-start line; `null` - no estimate. */
export function queueEtaOf(
  estimatedStartAt: string | null | undefined,
  now: number,
): { readonly key: 'jobs.queueEtaSoon' } | { readonly key: 'jobs.queueEta'; readonly params: { readonly minutes: number } } | null {
  if (estimatedStartAt === null || estimatedStartAt === undefined) return null;
  const at = Date.parse(estimatedStartAt);
  if (Number.isNaN(at)) return null;
  const left = at - now;
  if (left < SoonMs) return { key: 'jobs.queueEtaSoon' };
  return { key: 'jobs.queueEta', params: { minutes: Math.max(1, Math.ceil(left / MinuteMs)) } };
}

/** The full queue line or `null` when there is no position (then the ordinary text remains). */
export function queueText(info: QueueInfo, now: number = Date.now()): string | null {
  const position = info.queuePosition;
  if (position === null || position === undefined) return null;
  const head = t('jobs.queuePosition', { position });
  const eta = queueEtaOf(info.estimatedStartAt, now);
  if (eta === null) return head;
  const tail = 'params' in eta ? t('jobs.queueEta', eta.params) : t('jobs.queueEtaSoon');
  return `${head}. ${tail}`;
}

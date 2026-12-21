import { apiFetch, EcrApiError } from '@/api/client';
import type { HealthReport } from '@/api/types';

/**
 * The `/health/ready` response together with whether the server considers the system ready.
 *
 * `ready: false` — the server answered `503`, but with a full check report:
 * this is a system state that must be SHOWN, not a request failure.
 */
export interface Readiness {
  report: HealthReport;
  ready: boolean;
}

/**
 * Reads `/health/ready` (audit U2).
 *
 * ⛔ Defect: `MapHealthChecks` returns `503` every time the summary state is
 * `Unhealthy`, — and exactly THEN the body carries the most important: which check failed and
 * why. `apiFetch` throws on any `!ok`, so the health page showed
 * a generic «service unavailable» error at exactly the moment when the administrator
 * opened it to find out WHAT is unavailable.
 *
 * ⚠ The report is restored from `EcrApiError`, because `problemBodyOf` (`api/client.ts`)
 * parses the failure body as `problem+json`: the report's `status` (`"Unhealthy"`)
 * lands in `problem.status`, and `checks`/`totalDurationMs` — in the extension
 * (`extensions2`). A report is distinguished from a real `problem+json` by a combination
 * of signs: `errorCode` was composed by the transport (`HTTP-503`, i.e. there is no code in the body),
 * `status` is a string, not a number, and `checks` is an array of checks of the right shape.
 * A `problem+json` from ECR itself (`ECR-SYS-0503`), a body without a report, broken JSON
 * or a network failure remain an error — showing a generic error there
 * is correct.
 */
export async function fetchReadiness(): Promise<Readiness> {
  try {
    return { report: await apiFetch<HealthReport>('/health/ready'), ready: true };
  } catch (error) {
    const report = reportFromUnavailable(error);

    if (report === null) throw error;

    return { report, ready: false };
  }
}

function reportFromUnavailable(error: unknown): HealthReport | null {
  if (!(error instanceof EcrApiError)) return null;

  const { problem } = error;

  if (problem.errorCode !== 'HTTP-503') return null;

  const status: unknown = problem.status;
  const checks = problem.extensions2?.['checks'];

  if (typeof status !== 'string' || !Array.isArray(checks)) return null;

  const parsed: HealthReport['checks'] = [];

  for (const candidate of checks) {
    const check = checkOf(candidate);

    if (check === null) return null;

    parsed.push(check);
  }

  const duration = problem.extensions2?.['totalDurationMs'];

  return {
    status,
    checks: parsed,
    totalDurationMs: typeof duration === 'number' ? duration : 0,
  };
}

function checkOf(value: unknown): HealthReport['checks'][number] | null {
  if (typeof value !== 'object' || value === null) return null;

  const raw = value as Record<string, unknown>;

  if (typeof raw['name'] !== 'string' || typeof raw['status'] !== 'string') return null;

  const data = raw['data'];

  return {
    name: raw['name'],
    status: raw['status'],
    description: typeof raw['description'] === 'string' ? raw['description'] : null,
    durationMs: typeof raw['durationMs'] === 'number' ? raw['durationMs'] : 0,
    data: typeof data === 'object' && data !== null && !Array.isArray(data)
      ? (data as Record<string, unknown>)
      : {},
  };
}

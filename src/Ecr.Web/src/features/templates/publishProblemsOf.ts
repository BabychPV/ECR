import { EcrApiError } from '@/api/client';
import type { DiagnosticInfo } from '@/api/types';

/**
 * The list of problems for which the server refused to publish a template version.
 *
 * ⛔ A2-01: a publication refusal carries the LIST in `details.diagnostics` (on the wire —
 * a flat field `diagnostics`), but the toast showed only the main sentence:
 * "… the first is ECR-TMPL-4224 at position 0". The template author saw neither the
 * rules, nor the table, nor any of the other problems — while publication refuses with ALL
 * at once, so as not to fix them one by one.
 */
export function publishProblemsOf(error: unknown): DiagnosticInfo[] {
  if (!(error instanceof EcrApiError)) return [];

  const list = error.problem.extensions2?.['diagnostics'];

  if (!Array.isArray(list)) return [];

  return list.filter(
    (item): item is DiagnosticInfo =>
      typeof item === 'object' && item !== null && typeof (item as { code?: unknown }).code === 'string',
  );
}

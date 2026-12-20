import type { MethodologyCoverageDto } from '@/features/methodologies/api';
import type { ScriptOutlineDto } from './types';

/**
 * Script outputs without an active column binding, via the existing version
 * coverage endpoint (`GET …/coverage`): an output without bindings, or one the coverage
 * does not know yet (script not saved or without diagnostics).
 */
export function outputsWithoutColumn(
  outline: ScriptOutlineDto | null,
  coverage: Pick<MethodologyCoverageDto, 'outputs'> | undefined,
): ReadonlySet<string> {
  if (outline === null || coverage === undefined) return new Set();

  const bound = new Set(
    coverage.outputs.filter((item) => item.bindings.length > 0).map((item) => item.code),
  );
  return new Set(outline.outputs.map((output) => output.code).filter((code) => !bound.has(code)));
}

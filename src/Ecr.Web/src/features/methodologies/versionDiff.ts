import type { MethodologyDraftVersionDto } from '@/api/types';
import type { MethodologyVersionDiffDto } from '@/features/methodologies/api';

/**
 * Decisions of methodology version comparison (`BE-25`) that are not markup.
 *
 * ⚠ The server compares exactly three sets — formulas, constants, test cases
 * (`CompareMethodologyVersionsHandler`). Selection rules, bindings and modes
 * are NOT in the response, so there is neither a group nor a label for them here.
 */
export type MethodologyDiffItem = MethodologyVersionDiffDto['items'][number];

/** Groups in display order — the same in which the server returns them. */
export const DiffKinds = ['Formula', 'Constant', 'TestCase'] as const;

export type DiffKind = (typeof DiffKinds)[number];

/**
 * Default base version for comparison with `targetId`.
 *
 * ⚠ Decision: the nearest PREVIOUS published one, otherwise simply the previous one.
 * A published one is what is calculated now, so comparing a draft with it
 * answers the question "what will change if this is published".
 *
 * ⚠ "Previous" is by `id`, not by `versionNumber`: the number is a free string
 * (`2026.1`, `2026.10`, `v2`), and a lexical comparison would give a wrong order;
 * `id` is issued by the server in creation order.
 *
 * ⚠ For the oldest version there is no previous one — then the nearest next one
 * (published first), so that "Compare" does not lead to an empty dialog.
 */
export function defaultBaseVersion(
  versions: readonly MethodologyDraftVersionDto[],
  targetId: number,
): MethodologyDraftVersionDto | undefined {
  const others = versions.filter((version) => version.id !== targetId);

  const earlier = others.filter((version) => version.id < targetId).sort((a, b) => b.id - a.id);
  const later = others.filter((version) => version.id > targetId).sort((a, b) => a.id - b.id);

  return (
    earlier.find((version) => version.status === 'Published') ??
    earlier[0] ??
    later.find((version) => version.status === 'Published') ??
    later[0]
  );
}

/** Differences laid out by sets; the order within — as on the server. */
export function groupDiff(
  items: readonly MethodologyDiffItem[],
): Readonly<Record<DiffKind, readonly MethodologyDiffItem[]>> {
  return {
    Formula: items.filter((item) => item.kind === 'Formula'),
    Constant: items.filter((item) => item.kind === 'Constant'),
    TestCase: items.filter((item) => item.kind === 'TestCase'),
  };
}

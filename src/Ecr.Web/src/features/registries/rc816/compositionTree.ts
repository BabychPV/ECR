import type { RegistryDefDto, RegistryDefinitionDto } from '@/api/types';
import { childSumRules, compositionOf, type ChildSumRule, type CompositionLink } from './composition';

/** The deepest level the editor shows (the root is level 0). */
export const MaxCompositionDepth = 4;

/** A composition tree node: a registry, its link to the parent and parts. */
export interface CompositionNode {
  readonly definition: RegistryDefinitionDto;
  /** The link to the parent; `null` — the editor root. */
  readonly link: CompositionLink | null;
  /** "Sum of children" rules of the parent that compute THIS registry. */
  readonly sums: readonly ChildSumRule[];
  readonly children: readonly CompositionNode[];
}

/**
 * The composition tree downward from the root: who is a part of whom (`ФВ-8.16`, "the chain is found by itself",
 * FEATURE-REGISTRY-TABLES §8.4).
 *
 * ⚠ The server does not return the incoming relations of a registry, so the part candidates are registries from the list
 * that have a `Lookup` field to this one; their descriptions are read, and those whose link to this one is
 * exactly `Composition`, not `Reference`, stay. A direct "registry parts" endpoint would save these
 * requests — named in the line report as something the server lacks.
 *
 * ⛔ The walk is bounded by depth and a visited set: the server does not allow composition cycles, but data
 * bypassing the description (mass import) may have them, and an eternal request loop is worse than an incomplete tree.
 *
 * @param root The root description.
 * @param registries The list of all registries.
 * @param load Reads a registry description by code.
 */
export async function buildCompositionTree(
  root: RegistryDefinitionDto,
  registries: readonly RegistryDefDto[],
  load: (code: string) => Promise<RegistryDefinitionDto>,
): Promise<CompositionNode> {
  const visited = new Set<number>([root.id]);

  async function walk(definition: RegistryDefinitionDto, link: CompositionLink | null, sums: readonly ChildSumRule[], depth: number): Promise<CompositionNode> {
    if (depth >= MaxCompositionDepth) return { definition, link, sums, children: [] };

    const candidates = registries.filter(
      (registry) =>
        !visited.has(registry.id)
        && registry.fields.some((field) => field.dataType === 'Lookup' && field.lookupRegistryDefId === definition.id),
    );

    const parentSums = childSumRules(definition);
    const loaded = await Promise.all(candidates.map((candidate) => load(candidate.code)));
    const children: CompositionNode[] = [];

    for (const child of loaded) {
      const childLink = compositionOf(child);
      if (childLink?.parentRegistryDefId !== definition.id || visited.has(child.id)) continue;

      visited.add(child.id);
      children.push(
        await walk(child, childLink, parentSums.filter((rule) => rule.child === child.code), depth + 1),
      );
    }

    children.sort((a, b) => a.definition.code.localeCompare(b.definition.code));
    return { definition, link, sums, children };
  }

  return walk(root, null, [], 0);
}

import { todayDateOnly } from '@/shared/format/dateOnly';
import type { NaeTreeNode } from '../airTypes';

/** Level of the source itself (NAE) in the tree: no new nodes are created under it. */
export const SourceLevelCode = 'SRC';

/**
 * The node is in force: `isActive` and the validity period has not ended. Retiring only closes `validTo`, while `isActive`
 * stays `true` ON PURPOSE (a server decision) - so "closed" is determined by `validTo` (`yyyy-mm-dd` dates are compared as strings).
 */
export function isLive(node: Pick<NaeTreeNode, 'isActive' | 'validTo'>, today: string): boolean {
  return node.isActive && (node.validTo === null || node.validTo === undefined || node.validTo >= today);
}

export interface NodeOption {
  readonly value: string;
  readonly label: string;
}

/**
 * Tree nodes under which a missing NAE can be created (all except the sources themselves), with a path label
 * "Atyrau › Offshore › Barges". The tree is flat: the path is assembled by `parentEntryId`; a cycle or orphan does not loop —
 * the path length is limited by the tree depth.
 *
 * ✎ W-7 (audit 2026-11): the default "today" is the person's calendar day (`todayDateOnly`), not UTC.
 */
export function nodeOptions(nodes: readonly NaeTreeNode[], today: string = todayDateOnly()): readonly NodeOption[] {
  const byId = new Map(nodes.map((node) => [node.id, node] as const));

  const pathOf = (node: NaeTreeNode): string => {
    const names: string[] = [];
    let current: NaeTreeNode | undefined = node;

    for (let depth = 0; current !== undefined && depth < 16; depth += 1) {
      names.unshift(current.display);
      current = current.parentEntryId === null ? undefined : byId.get(current.parentEntryId);
    }

    return names.join(' › ');
  };

  return nodes
    .filter((node) => isLive(node, today) && node.levelCode !== SourceLevelCode)
    .map((node) => ({ value: String(node.id), label: pathOf(node) }))
    .sort((a, b) => a.label.localeCompare(b.label));
}

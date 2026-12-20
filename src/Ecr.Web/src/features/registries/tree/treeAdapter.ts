import type { TreeLevel, TreeNode } from '@/shared/ui/TreeEditor';
import { localized } from '@/shared/i18n/localized';
import type { RegistryLevel, RegistryTreeNode } from './treeApi';

/**
 * A server tree node -> an editor node.
 *
 * ⚠ A node is "retired" when disabled or its validity window is already closed (`validTo` - the FIRST invalid day,
 * so `validTo <= today`). Dates are `YYYY-MM-DD` strings, compared as strings: the format is fixed, while `Date` would add a time zone.
 * A node that has not started yet (`validFrom` in the future) is NOT retired.
 */
export function toTreeNodes(nodes: readonly RegistryTreeNode[], today: string): TreeNode[] {
  return nodes.map((node) => ({
    id: node.id,
    parentId: node.parentEntryId,
    // NAE plan N2: the source is shown as "NaeCode · name"; the other levels and registries - the name only.
    label: node.naeCode !== undefined && node.naeCode !== null && node.naeCode !== '' ? `${node.naeCode} · ${node.display}` : node.display,
    code: node.code,
    levelCode: node.levelCode,
    ordinal: node.ordinal,
    retired: !node.isActive || (node.validTo !== null && node.validTo <= today),
    childCount: node.childCount,
    isMatch: node.isMatch,
  }));
}

/** Server levels -> editor levels (the name in the reader's language). */
export function toTreeLevels(levels: readonly RegistryLevel[]): TreeLevel[] {
  return [...levels]
    .sort((a, b) => a.ordinal - b.ordinal)
    .map((level) => ({
      code: level.code,
      ordinal: level.ordinal,
      name: localized(level.name) || level.code,
      isOptional: level.isOptional,
      allowsSelfNesting: level.allowsSelfNesting === true,
    }));
}

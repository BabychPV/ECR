import { t } from '@/shared/i18n';
import type { ResourceGrantDto } from '@/api/types';

/**
 * Human-readable labels for grant enums (audit U6): resource kind and access level.
 *
 * ⛔ Until then `GrantsPanel` printed the enum value as is — `Project`, `Sheet`,
 * `Read`, `Manage`: a word from the code, the same for any interface language.
 *
 * ⚠ The keys are literals in each branch, not a template with the value: that way the
 * catalog guard sees them and requires a seed row (the same choice as in
 * `features/templates/enumLabels.ts`).
 *
 * ⚠ An unknown value (a new enum member on the server ahead of the client) —
 * the value itself, not empty: a person must see WHAT stands there.
 */

export type ResourceKind = ResourceGrantDto['resourceKind'];
type GrantLevel = ResourceGrantDto['level'];

/**
 * ⚠ `Registry` is here although the old enum did not offer it: the server knows such a
 * kind (`RegistryAccess.cs`), and a grant on a registry saved otherwise was shown as
 * an empty kind field — i.e. «some grant», about which you cannot tell what it is for.
 */
export const ResourceKinds: readonly ResourceKind[] = ['Project', 'Sheet', 'Table', 'Column', 'Registry'];

/** ⚠ `None` is not offered: absence of access is the absence of a grant or a deny. */
export const GrantLevels: readonly GrantLevel[] = ['Read', 'Write', 'Submit', 'Approve', 'Manage'];

export function resourceKindLabel(kind: string): string {
  switch (kind) {
    case 'Project':
      return t('enum.resourceKind.Project');
    case 'Sheet':
      return t('enum.resourceKind.Sheet');
    case 'Table':
      return t('enum.resourceKind.Table');
    case 'Column':
      return t('enum.resourceKind.Column');
    case 'Registry':
      return t('enum.resourceKind.Registry');
    default:
      return kind;
  }
}

export function grantLevelLabel(level: string): string {
  switch (level) {
    case 'Read':
      return t('enum.grantLevel.Read');
    case 'Write':
      return t('enum.grantLevel.Write');
    case 'Submit':
      return t('enum.grantLevel.Submit');
    case 'Approve':
      return t('enum.grantLevel.Approve');
    case 'Manage':
      return t('enum.grantLevel.Manage');
    default:
      return level;
  }
}

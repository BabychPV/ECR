import { t } from '@/shared/i18n';
import type { PermitHeaderRole } from '../../api/types';
import type { HeaderRoleDef, HeaderRoleGroup, PublishedRoles } from './headerRoles';

/*
 * The roles come from the server (`PermitTypeDto.headerRoles`): which there are, their type, which are required. Here is
 * only how they are called. Every key is a literal: the guard `EndpointCoverageTests` does not allow a key in a variable.
 */

const ColumnsGroup = 'columns';

/** Name of a role; one this client does not know yet is shown by its code. */
function roleName(code: string): string {
  switch (code) {
    case 'permit.number':
      return t('permits.headerRole.permitNumber');
    case 'permit.location':
      return t('permits.headerRole.permitLocation');
    case 'permit.issueDate':
      return t('permits.headerRole.permitIssueDate');
    case 'permit.actualEnd':
      return t('permits.headerRole.permitActualEnd');
    case 'report.form300':
      return t('permits.headerRole.reportForm300');
    case 'report.form301':
      return t('permits.headerRole.reportForm301');
    case 'report.form302':
      return t('permits.headerRole.reportForm302');
    case 'report.tox':
      return t('permits.headerRole.reportTox');
    default:
      return code;
  }
}

/** What changes for the permits of the type when the role moves. */
function roleImpact(code: string, count: number): string[] {
  switch (code) {
    case 'permit.number':
      return [t('permits.headerRole.impact.permitNumber', { count })];
    case 'permit.location':
      return [t('permits.headerRole.impact.permitLocation', { count })];
    case 'permit.issueDate':
      return [t('permits.headerRole.impact.permitIssueDate', { count }), t('permits.headerRole.impact.reportDays')];
    case 'permit.actualEnd':
      return [t('permits.headerRole.impact.permitActualEnd', { count }), t('permits.headerRole.impact.reportDays')];
    default:
      return [];
  }
}

export function headerRoleDefs(roles: readonly PermitHeaderRole[]): HeaderRoleDef[] {
  return roles.map((role) => ({
    code: role.code,
    name: roleName(role.code),
    dataType: role.dataType,
    required: role.required,
    group: role.reportColumn ? ColumnsGroup : undefined,
    impact: role.reportColumn ? () => [t('permits.headerRole.impact.reportColumn')] : (count) => roleImpact(role.code, count),
  }));
}

export function headerRoleGroups(): HeaderRoleGroup[] {
  return [
    {
      code: ColumnsGroup,
      title: (used, total) => t('permits.headerRole.columnsTitle', { used, total }),
      note: t('permits.headerRole.columnsNote'),
    },
  ];
}

/** Role → field of the published version; a type never published has none, so nothing counts as moved. */
export function publishedRolesOf(roles: readonly PermitHeaderRole[]): PublishedRoles {
  return Object.fromEntries(roles.flatMap((role) => (role.publishedField === null ? [] : [[role.code, role.publishedField]])));
}

import type { JSX } from 'react';
import { List, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { PermitTypeColumn } from '../../api/types';
import { dataTypeLabel } from '../labels';
import { fieldName, findColumn, holderOf, mismatchedRoles, missingRoles, movedRoles, type HeaderRoleDef, type PublishedRoles } from './headerRoles';
import { moveSentences } from './MoveRoleWarning';
import { Note } from './Note';

export interface HeaderPublishImpactProps {
  readonly columns: readonly PermitTypeColumn[];
  readonly roles: readonly HeaderRoleDef[];
  readonly published: PublishedRoles | undefined;
  readonly permitCount: number;
}

/**
 * The part of the publish dialog about header roles: what stops publishing (an empty required role, a role on a
 * field of another type) and, for each role that moved, what changes after publishing. Renders nothing when
 * the header has neither.
 */
export function HeaderPublishImpact({ columns, roles, published, permitCount }: HeaderPublishImpactProps): JSX.Element | null {
  const missing = missingRoles(columns, roles);
  const mismatched = mismatchedRoles(columns, roles);
  const moved = movedRoles(columns, roles, published);
  if (missing.length + mismatched.length + moved.length === 0) return null;
  const noField = t('permits.editor.header.none');
  return (
    <Stack gap="sm" data-testid="header-publish-impact">
      {missing.length + mismatched.length > 0 && (
        <Note tone="error" role="alert" title={t('permits.editor.header.publish.blocked')}>
          <List size="sm" spacing={2}>
            {missing.map((role) => (
              <List.Item key={`m-${role.code}`}>{t('permits.editor.header.publish.missing', { role: t(role.nameKey) })}</List.Item>
            ))}
            {mismatched.map((role) => (
              <List.Item key={`t-${role.code}`}>
                {t('permits.editor.header.publish.mismatch', { role: t(role.nameKey), type: dataTypeLabel(role.dataType) })}
              </List.Item>
            ))}
          </List>
          <Text size="sm" mt="xs">
            {t('permits.editor.header.publish.kept')}
          </Text>
        </Note>
      )}
      {moved.map((role) => {
        const was = published?.[role.code];
        const from = findColumn(columns, was);
        const to = holderOf(columns, role.code);
        return (
          <Note key={role.code} tone="warning" role="status">
            <Stack gap="xs">
              {moveSentences(role, from === undefined ? (was ?? noField) : fieldName(from), to === undefined ? noField : fieldName(to), permitCount).map(
                (line, index) => (
                  <Text key={index} size="sm">
                    {line}
                  </Text>
                ),
              )}
            </Stack>
          </Note>
        );
      })}
    </Stack>
  );
}

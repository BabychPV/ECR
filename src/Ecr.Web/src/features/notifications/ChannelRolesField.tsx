import type { JSX } from 'react';
import { MultiSelect, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { RoleView } from '@/api/types';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';

/**
 * Recipient roles of a mail channel (`D-263`): the email goes to active users of these roles who have
 * a mail address, each in their own language. There are no named individuals here.
 *
 * ⚠ The role list requires the `Security.ManageRoles` right. Without it (or on refusal) there is no choice, but the roles
 * already set on the channel REMAIN: the form returns them as is, and does not silently erase them on save.
 */
export function ChannelRolesField({
  value,
  onChange,
}: {
  readonly value: readonly number[];
  readonly onChange: (ids: number[]) => void;
}): JSX.Element {
  const session = useSession();
  const canList = can(session.data, 'Security.ManageRoles');
  const roles = useQuery({
    queryKey: ['roles'],
    queryFn: () => apiFetch<RoleView[]>('/api/v1/roles'),
    enabled: canList,
  });

  if (!canList || roles.error !== null) {
    return (
      <Text size="sm" c="dimmed" data-channel-roles="unavailable">
        {t('notifications.channelRolesUnavailable')}
      </Text>
    );
  }

  return (
    <MultiSelect
      label={t('notifications.channelRoles')}
      description={t('notifications.channelRolesHint')}
      data={(roles.data ?? []).map((role) => ({
        value: String(role.id),
        label: role.code,
      }))}
      value={value.map(String)}
      searchable
      onChange={(ids) => onChange(ids.map(Number))}
    />
  );
}

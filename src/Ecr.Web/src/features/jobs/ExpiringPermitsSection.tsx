import type { JSX } from 'react';
import { Anchor, Card, Group, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import type { PermitListItem } from '@/features/permits/api/types';
import { isEndingSoon, permitHref, permitTypeName } from '@/features/permits/list/permitsListModel';
import { fetchAllPermits, permitsListKeys } from '@/features/permits/list/usePermits';
import { MyTasksSection } from './MyTasksSection';

/** The permission to read the permits list — the same one that opens `/admin/permits` (`routes.ts`, `PermitsController`). */
export const PermitsViewPermission = 'Registry.View';

/**
 * ✎ AC-22: permits that are expiring — the nearest on top.
 *
 * ⛔ The window is the same `isEndingSoon` (`EndingSoonDays`) that draws "Ends in N days" and the "ending within N days" indicator
 * on the Permits page: a second threshold here would diverge from them. `endsInDays` is computed by the server for today.
 */
export function expiringPermits(items: readonly PermitListItem[] | undefined): PermitListItem[] {
  return (items ?? [])
    .filter(isEndingSoon)
    .sort((a, b) => (a.endsInDays ?? 0) - (b.endsInDays ?? 0) || a.number.localeCompare(b.number));
}

/**
 * ✎ AC-22: the "Permits ending soon" block in the "My tasks" drawer.
 *
 * A permit that expires in 34 days warned the owner nowhere: "Ends in N days" is visible only to someone who opened
 * Permits themselves. Here — a reminder with a link to the permit.
 *
 * ⛔ Only for someone who can see permits (`Registry.View`), and only those the server gives them: there is no request
 * without the permission at all (otherwise `403` on every opening of the drawer). The cache key is shared with the Permits page (`permitsListKeys`):
 * one list, one response.
 *
 * Empty, loading and failed states stay silent: the reminder is not the main content of the drawer, and its failure
 * must not hide the background tasks beneath it.
 */
export function ExpiringPermitsSection({
  opened,
  onNavigate,
}: {
  readonly opened: boolean;
  /** Navigate to the permit: the drawer closes. */
  readonly onNavigate?: (() => void) | undefined;
}): JSX.Element | null {
  const session = useSession();
  const mayView = can(session.data, PermitsViewPermission);
  const permits = useQuery({
    queryKey: permitsListKeys.list(),
    queryFn: fetchAllPermits,
    enabled: opened && mayView,
  });

  if (!mayView) return null;

  const items = expiringPermits(permits.data);
  if (items.length === 0) return null;

  return (
    <MyTasksSection id="my-tasks-permits" title={t('myTasks.permits.title')} count={items.length}>
      {items.map((item) => (
        <Card withBorder padding="xs" key={item.id} data-expiring-permit={item.id}>
          <Group justify="space-between" wrap="nowrap" gap="xs">
            <div>
              <Anchor component={Link} to={permitHref(item.id)} size="sm" fw={500} onClick={onNavigate}>
                {item.number}
              </Anchor>
              <Text size="xs" c="dimmed">
                {permitTypeName(item)}
              </Text>
            </div>
            <Text size="xs" c="dimmed" ta="right">
              {t('permits.list.endsIn', { days: item.endsInDays ?? 0 })}
            </Text>
          </Group>
        </Card>
      ))}
    </MyTasksSection>
  );
}

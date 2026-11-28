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

/** Право читати перелік дозволів — те саме, що відкриває `/admin/permits` (`routes.ts`, `PermitsController`). */
export const PermitsViewPermission = 'Registry.View';

/**
 * ✎ AC-22: дозволи, що закінчуються, — найближчі зверху.
 *
 * ⛔ Вікно — те саме `isEndingSoon` (`EndingSoonDays`), що малює «Ends in N days» і показник «ending within N days»
 * на сторінці Permits: другий поріг тут розійшовся б із ними. `endsInDays` рахує сервер на сьогодні.
 */
export function expiringPermits(items: readonly PermitListItem[] | undefined): PermitListItem[] {
  return (items ?? [])
    .filter(isEndingSoon)
    .sort((a, b) => (a.endsInDays ?? 0) - (b.endsInDays ?? 0) || a.number.localeCompare(b.number));
}

/**
 * ✎ AC-22: блок «Permits ending soon» у шухляді «My tasks».
 *
 * Дозвіл, що закінчується за 34 дні, ніде не попереджав власника: «Ends in N days» видно лише тому, хто сам відкрив
 * Permits. Тут — нагадування з посиланням на дозвіл.
 *
 * ⛔ Лише тому, хто може бачити дозволи (`Registry.View`), і лише ті, що сервер йому віддає: запиту без права немає
 * взагалі (інакше `403` на кожне відкриття шухляди). Ключ кешу — спільний зі сторінкою Permits (`permitsListKeys`):
 * один перелік, одна відповідь.
 *
 * Порожній, завантажувальний і провалений стани мовчать: нагадування — не основний вміст шухляди, а його відмова
 * не має закривати фонові задачі під ним.
 */
export function ExpiringPermitsSection({
  opened,
  onNavigate,
}: {
  readonly opened: boolean;
  /** Перехід на дозвіл: шухляда закривається. */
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

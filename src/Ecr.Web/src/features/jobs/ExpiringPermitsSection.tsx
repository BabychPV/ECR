import type { JSX } from 'react';
import { Anchor, Card, Group, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { formatCount } from '@/shared/format/plural';
import { permitHref } from '@/features/permits/list/permitsListModel';
import { keptRead } from '@/shared/ui/keptRead';
import { MyTasksSection } from './MyTasksSection';
import { permitTaskItems, usePermitTasks, type PermitTaskItem } from './usePermitTasks';

/**
 * F295 (was AC-22): the "Permits to renew" block of the "My tasks" drawer - the ended permits on top, then the nearest end.
 *
 * Whose task it is, what is used and what is replaced is decided by the server; the block shows nothing to who may not renew permits, and
 * nothing when all is in order. A failure is visible with a retry, like in the neighbouring blocks: the button counts these rows. A list that
 * could not be read again stays under the notice (F322); a refusal takes it away.
 */
export function ExpiringPermitsSection({
  opened,
  onNavigate,
}: {
  readonly opened: boolean;
  /** Navigate to the permit: the drawer closes. */
  readonly onNavigate?: (() => void) | undefined;
}): JSX.Element | null {
  const { mine, query: tasks } = usePermitTasks(opened);
  if (!mine) return null;

  const { lost, notice } = keptRead(tasks);
  if (lost !== null) {
    return (
      <Text size="sm" c="dimmed" mb="md" role="alert" data-testid="my-tasks-permits-error">
        {t('myTasks.permits.error')}{' '}
        <Anchor component="button" type="button" size="sm" onClick={() => void tasks.refetch()}>
          {t('common.retry')}
        </Anchor>
      </Text>
    );
  }

  const items = permitTaskItems(tasks.data);
  if (items.length === 0) return notice;
  const more = tasks.data?.hasMore === true;

  return (
    <MyTasksSection
      id="my-tasks-permits"
      title={t('myTasks.permits.title')}
      count={`${String(items.length)}${more ? '+' : ''}`}
    >
      {notice}
      {items.map((item) => (
        <Card withBorder padding="xs" key={item.id} data-expiring-permit={item.id}>
          <Group justify="space-between" wrap="nowrap" gap="xs">
            <div>
              <Anchor component={Link} to={permitHref(item.id)} size="sm" fw={500} onClick={onNavigate}>
                {item.number}
              </Anchor>
              <Text size="xs" c="dimmed">
                {localized({ values: item.typeNameL10n }) || item.typeCode}
              </Text>
            </div>
            {item.endsInDays > 0 ? (
              <Text size="xs" c="dimmed" ta="right">
                {endText(item)}
              </Text>
            ) : (
              <Text size="xs" c="var(--ecr-danger)" fw={500} ta="right" data-permit-ended="">
                {endText(item)}
              </Text>
            )}
          </Group>
        </Card>
      ))}
      {more && (
        <Text size="xs" c="dimmed" role="note" data-list-part="">
          {t('myTasks.permits.part', { count: String(items.length) })}
        </Text>
      )}
    </MyTasksSection>
  );
}

/** `endsInDays` counts to the first day the permit is not in force: zero is today. */
function endText(item: PermitTaskItem): string {
  if (item.endsInDays > 0) return formatCount(item.endsInDays, 'myTasks.permits.endsIn');
  if (item.endsInDays === 0) return t('myTasks.permits.endedToday');

  return formatCount(-item.endsInDays, 'myTasks.permits.ended');
}

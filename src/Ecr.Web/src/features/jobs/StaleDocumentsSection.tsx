import type { JSX } from 'react';
import { Anchor, Card, Group, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import { formatDateTime } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import { staleDocumentHref } from './myTasks';
import { MyTasksSection } from './MyTasksSection';
import { useStaleDocuments } from './useStaleDocuments';

/**
 * The "Need recalculation" block in the "My tasks" drawer.
 *
 * Purpose (human decision): if "Recalculate" was not pressed, the system remembers and reminds. There is no auto-recalculation, so
 * the list here is the only place where a trace remains. The empty and loading states are silent (the block does not get in the way of
 * the task list); a failure is visible, not mute (`L10`).
 */
export function StaleDocumentsSection({
  opened,
  onNavigate,
}: {
  readonly opened: boolean;
  /** Navigation to a document: the drawer closes, otherwise it stays over it. */
  readonly onNavigate?: (() => void) | undefined;
}): JSX.Element | null {
  const stale = useStaleDocuments(opened);

  if (stale.error !== null) {
    return (
      <Text size="sm" c="dimmed" mb="md" data-testid="my-tasks-stale-error">
        {t('jobs.staleDocuments.error')}{' '}
        <Anchor component="button" type="button" size="sm" onClick={stale.refetch}>
          {t('common.retry')}
        </Anchor>
      </Text>
    );
  }
  if (stale.items.length === 0) return null;

  return (
    <MyTasksSection id="my-tasks-stale" title={t('jobs.staleDocuments.title')} count={stale.items.length}>
      <Text size="xs" c="dimmed">
        {t('jobs.staleDocuments.hint')}
      </Text>
      {stale.items.map(({ document, periodKey }) => (
        <Card withBorder padding="xs" key={`${String(document.id)}:${String(periodKey)}`} data-stale-document={document.id}>
          <Group justify="space-between" wrap="nowrap" gap="xs">
            <div>
              <Text size="sm" fw={500}>
                {document.businessKey}
              </Text>
              {document.resultsStaleSince != null && (
                <Text size="xs" c="dimmed">
                  {t('jobs.staleDocuments.since', { date: formatDateTime(document.resultsStaleSince) })}
                </Text>
              )}
            </div>
            <Anchor component={Link} to={staleDocumentHref(document.id, periodKey)} size="sm" onClick={onNavigate}>
              {t('jobs.staleDocuments.open')}
            </Anchor>
          </Group>
        </Card>
      ))}
    </MyTasksSection>
  );
}

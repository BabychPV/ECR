import type { JSX } from 'react';
import { Anchor, Card, Group, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import { formatDateTime } from '@/shared/format/datetime';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { ListPartNote } from '@/shared/ui/ListPartNote';
import type { ListPart } from '@/shared/ui/listPart';
import { staleDocumentHref } from './myTasks';
import { MyTasksSection } from './MyTasksSection';
import { useStaleDocuments } from './useStaleDocuments';

/**
 * The "Need recalculation" block in the "My tasks" drawer.
 *
 * Purpose (human decision): if "Recalculate" was not pressed, the system remembers and reminds. There is no auto-recalculation, so
 * the list here is the only place where a trace remains. The empty and loading states are silent (the block does not get in the way of
 * the task list), unless a part of the projects or months was not looked at; a failure is visible, not mute (`L10`).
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
  // Projects or months nobody looked at: with nothing found among the others the block must not be silent.
  const looked = [
    ...(stale.projectsPart === null ? [] : [lookedText('jobs.staleDocuments.projectsPart', stale.projectsPart)]),
    ...(stale.periodsPart === null ? [] : [lookedText('jobs.staleDocuments.periodsPart', stale.periodsPart)]),
  ];
  if (stale.items.length === 0 && (stale.isPending || looked.length === 0)) return null;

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
      <ListPartNote part={stale.documentsPart} />
      {looked.map((text) => (
        <Text key={text} size="xs" c="dimmed" role="note" data-list-part="">
          {text}
        </Text>
      ))}
    </MyTasksSection>
  );
}

function lookedText(key: 'jobs.staleDocuments.projectsPart' | 'jobs.staleDocuments.periodsPart', part: ListPart): string {
  return t(key, { shown: formatNumber(part.shown), total: formatNumber(part.total ?? part.shown) });
}

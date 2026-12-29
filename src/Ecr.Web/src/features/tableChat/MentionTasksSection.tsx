import type { JSX } from 'react';
import { Anchor, Card, Group, Stack, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { t } from '@/shared/i18n';
import { ListPartNote } from '@/shared/ui/ListPartNote';
import { Timestamp } from '@/shared/ui/Timestamp';
import { MyTasksSection } from '@/features/jobs/MyTasksSection';
import { isChatUnavailable, useMentionTasks } from './api';
import { chatKey } from './chatKey';
import { DiscussionPanelValue } from './chatStore';
import type { MentionTask } from './types';

/**
 * Address of the discussion a mention leads to: the document, its period, the table and the open panel.
 *
 * ⛔ A literal, not `generatePath(routes.documentDetail.path)`: `features` do not import `app` (the same rule as in
 * `MyTasksDrawer.myTaskDocumentHref`). A divergence from the route registry is caught by
 * `__tests__/MentionTasksSection.test.tsx`.
 */
export function mentionTaskHref(
  task: Pick<MentionTask, 'documentId' | 'periodKey' | 'tableCode' | 'sheetCopyId'> & Partial<Pick<MentionTask, 'sheetCode'>>,
): string {
  // Portion 6: the same code on several sheets — the link opens the sheet of the mention (a copy names itself below).
  const sheet = task.sheetCopyId == null ? (task.sheetCode ?? null) : null;
  const query = new URLSearchParams({
    ...(sheet === null ? {} : { sheet }),
    periodKey: String(task.periodKey),
    // TC02: a mention in a copy's chat leads to THAT copy (`CODE#sheetCopyId`; `DocumentPage` opens its sheet).
    table: chatKey(task.tableCode, task.sheetCopyId),
    panel: DiscussionPanelValue,
  });

  return `/documents/${String(task.documentId)}?${query.toString()}`;
}

/**
 * The "mentions" block of the My tasks drawer: unread `@mentions` of the current user in table discussions.
 * A mention disappears from here once the chat is read (the server clears it), so the block needs no "done" action.
 *
 * ⚠ Same manners as the sibling sections: loading and empty are silent; a failure is visible with a retry. A server
 * that does not know the route yet (`404`) is an empty block, not "could not load" for everybody.
 */
export function MentionTasksSection({
  opened,
  onNavigate,
}: {
  readonly opened: boolean;
  /** Navigation to the document: the drawer closes, otherwise it stays above the panel. */
  readonly onNavigate?: (() => void) | undefined;
}): JSX.Element | null {
  const query = useMentionTasks(opened);

  if (query.error !== null) {
    if (isChatUnavailable(query.error)) return null;

    return (
      <Text size="sm" c="dimmed" mb="md" data-testid="my-tasks-mentions-error">
        {t('tableChat.tasksError')}{' '}
        <Anchor component="button" type="button" size="sm" onClick={() => void query.refetch()}>
          {t('common.retry')}
        </Anchor>
      </Text>
    );
  }

  const items = query.data?.items ?? [];
  const part = query.data?.part ?? null;
  if (items.length === 0 && part === null) return null;

  return (
    <MyTasksSection id="my-tasks-mentions" title={t('tableChat.tasksTitle')} count={`${String(items.length)}${part === null ? '' : '+'}`}>
      {items.map((task) => (
        <Card withBorder padding="xs" key={task.messageId} data-mention-task={task.messageId}>
          <Stack gap="xs">
            <Group justify="space-between" wrap="nowrap" gap="xs">
              <Text size="sm" fw={500}>
                {t('tableChat.taskLine', {
                  author: task.authorName,
                  table: task.tableCode,
                  period: formatPeriodKey(task.periodKey, task.periodKind ?? undefined),
                })}
              </Text>
              <Text size="xs" c="dimmed">
                <Timestamp value={task.createdAt} />
              </Text>
            </Group>
            <Text size="sm" data-mention-snippet="" style={{ overflowWrap: 'anywhere' }}>
              {task.snippet}
            </Text>
            <Group justify="flex-end">
              <Anchor component={Link} to={mentionTaskHref(task)} size="sm" onClick={onNavigate} data-action="open">
                {t('tableChat.taskOpen')}
              </Anchor>
            </Group>
          </Stack>
        </Card>
      ))}
      <ListPartNote part={part} />
    </MyTasksSection>
  );
}

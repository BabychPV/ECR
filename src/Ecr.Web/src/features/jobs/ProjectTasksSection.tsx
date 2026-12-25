import type { JSX } from 'react';
import { Anchor, Button, Card, Group, Stack, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { MyTasksSection } from './MyTasksSection';
import { projectTaskHref, projectTaskItems, useProjectTasks, type ProjectTaskItem } from './useProjectTasks';

/**
 * ✎ project-window (stage 6, §9 p.5): the "Project tasks" block in the "My tasks" drawer - activate the next
 * year's draft, submit/approve sheets for archiving, assign a source project for the year (also when last year's source project
 * of the flow has no successor, §7.7).
 *
 * Precedent - `ReturnedSheetsSection`: the empty and loading states are silent, a failure is visible with a retry. The row
 * disappears by itself once the condition is met (a live request on the server).
 */
export function ProjectTasksSection({
  opened,
  onNavigate,
}: {
  readonly opened: boolean;
  /** Navigation to the task page: the drawer closes. */
  readonly onNavigate?: () => void;
}): JSX.Element | null {
  const query = useProjectTasks(opened);

  if (query.error !== null) {
    return (
      <Text size="sm" c="dimmed" mb="md" data-testid="my-tasks-projects-error">
        {t('myTasks.projectTasks.error')}{' '}
        <Anchor component="button" type="button" size="sm" onClick={() => void query.refetch()}>
          {t('common.retry')}
        </Anchor>
      </Text>
    );
  }
  const items = projectTaskItems(query.data);
  // Projects the server did not look at: with nothing found among the others the block must not be silent.
  const checked = query.data?.pages[0]?.archivePart ?? null;
  const drafts = query.data?.pages[0]?.activationPart ?? null;
  if (items.length === 0 && checked === null && drafts === null) return null;

  return (
    <MyTasksSection
      id="my-tasks-projects"
      title={t('myTasks.projectTasks.title')}
      count={`${String(items.length)}${query.hasNextPage ? '+' : ''}`}
    >
      {items.map((item) => (
        <ProjectTaskRow key={`${item.kind}:${String(item.projectId)}`} item={item} onNavigate={onNavigate} />
      ))}
      {drafts !== null && (
        <Text size="xs" c="dimmed" role="note" data-list-part="">
          {t('myTasks.projectTasks.activationPart', { shown: String(drafts.shown), total: String(drafts.total ?? '') })}
        </Text>
      )}
      {checked !== null && (
        <Text size="xs" c="dimmed" role="note" data-list-part="">
          {t('myTasks.projectTasks.archivePart', { shown: String(checked.shown), total: String(checked.total ?? '') })}
        </Text>
      )}
      {query.hasNextPage && (
        <Button
          variant="subtle"
          size="xs"
          loading={query.isFetchingNextPage}
          onClick={() => void query.fetchNextPage()}
          data-testid="my-tasks-projects-more"
        >
          {t('myTasks.projectTasks.more')}
        </Button>
      )}
    </MyTasksSection>
  );
}

function ProjectTaskRow({
  item,
  onNavigate,
}: {
  readonly item: ProjectTaskItem;
  readonly onNavigate: (() => void) | undefined;
}): JSX.Element {
  const year = String(item.year);
  const { title, details, action } = describe(item, year);

  return (
    <Card withBorder padding="xs" data-project-task={item.kind} data-project-task-project={item.projectId}>
      <Stack gap="xs">
        <div>
          <Text size="sm" fw={500}>
            {title}
          </Text>
          <Text size="xs" c="dimmed">
            {item.projectCode} · {year}
          </Text>
          {details !== null && (
            <Text size="xs" c="dimmed" data-project-task-details="">
              {details}
            </Text>
          )}
        </div>
        <Group justify="flex-end">
          <Anchor component={Link} to={projectTaskHref(item)} size="sm" data-action="open-project-task" onClick={onNavigate}>
            {action}
          </Anchor>
        </Group>
      </Stack>
    </Card>
  );
}

function describe(item: ProjectTaskItem, year: string): { title: string; details: string | null; action: string } {
  switch (item.kind) {
    case 'ActivateProject':
      return {
        title: t('myTasks.projectTasks.activate', { year }),
        details: t('myTasks.projectTasks.activateHint', { year }),
        action: t('myTasks.projectTasks.openLifecycle'),
      };
    case 'ArchiveSheets':
      return {
        title: t('myTasks.projectTasks.archive', { year }),
        details: t('myTasks.projectTasks.archiveCounts', {
          returned: String(item.returned),
          submitted: String(item.submittedNotApproved),
        }),
        action: t('myTasks.projectTasks.openReadiness'),
      };
    case 'SourceProjectNoSuccessor':
      // ✎ §7.7: projectCode - last year's source project without a successor, year - a new year without a source.
      return {
        title: t('myTasks.projectTasks.noSuccessor', { year }),
        details:
          item.calcSubjectCode === null || item.calcSubjectCode === undefined
            ? t('myTasks.projectTasks.noSuccessorStreams', { project: item.projectCode, count: String(item.streams) })
            : t('myTasks.projectTasks.noSuccessorStream', { project: item.projectCode, stream: item.calcSubjectCode }),
        action: t('myTasks.projectTasks.openStreams'),
      };
    default:
      return {
        title: t('myTasks.projectTasks.source', { year }),
        details:
          item.calcSubjectCode === null || item.calcSubjectCode === undefined
            ? t('myTasks.projectTasks.sourceStreams', { count: String(item.streams) })
            : t('myTasks.projectTasks.sourceStream', { stream: item.calcSubjectCode }),
        action: t('myTasks.projectTasks.openStreams'),
      };
  }
}

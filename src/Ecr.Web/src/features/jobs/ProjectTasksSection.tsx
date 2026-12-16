import type { JSX } from 'react';
import { Anchor, Button, Card, Group, Stack, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { MyTasksSection } from './MyTasksSection';
import { projectTaskHref, projectTaskItems, useProjectTasks, type ProjectTaskItem } from './useProjectTasks';

/**
 * ✎ project-window (етап 6, §9 п.5): блок «Завдання проєктів» у шухляді «My tasks» - активувати чернетку наступного
 * року, подати/погодити аркуші для архівації, призначити проєкт-джерело на рік (також коли торішній проєкт-джерело
 * потоку не має наступника, §7.7).
 *
 * Прецедент - `ReturnedSheetsSection`: порожній і завантажувальний стани мовчать, відмова видима з повтором. Рядок
 * зникає сам, щойно умову виконано (живий запит на сервері).
 */
export function ProjectTasksSection({
  opened,
  onNavigate,
}: {
  readonly opened: boolean;
  /** Перехід на сторінку завдання: шухляда закривається. */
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
  if (items.length === 0) return null;

  return (
    <MyTasksSection
      id="my-tasks-projects"
      title={t('myTasks.projectTasks.title')}
      count={`${String(items.length)}${query.hasNextPage ? '+' : ''}`}
    >
      {items.map((item) => (
        <ProjectTaskRow key={`${item.kind}:${String(item.projectId)}`} item={item} onNavigate={onNavigate} />
      ))}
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
          notSubmitted: String(item.notSubmitted),
          submitted: String(item.submittedNotApproved),
        }),
        action: t('myTasks.projectTasks.openReadiness'),
      };
    case 'SourceProjectNoSuccessor':
      // ✎ §7.7: projectCode - торішній проєкт-джерело без наступника, year - новий рік без джерела.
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

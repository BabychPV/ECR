import { useState, type JSX } from 'react';
import { Anchor, Button, Card, Group, Stack, Text } from '@mantine/core';
import { Link } from 'react-router-dom';
import { formatDateTime } from '@/shared/format/datetime';
import { useProjectPeriodName } from '@/features/projects/projectPeriodName';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { MyTasksSection } from './MyTasksSection';
import { approvalQueueHref } from './useApprovalQueue';
import { returnedSheetItems, useReturnedSheets, type ReturnedSheetItem } from './useReturnedSheets';

/** A reason that is longer collapses to three lines with "show in full" (length in characters or lines). */
const ReasonClampChars = 180;
const ReasonClampLines = 3;

/**
 * ✎ D-449: the "Returned for rework" block in the "My tasks" drawer - sheets that the approver returned to me
 * (the document owner or a participant with the right to write), with the reason, who returned it and when.
 *
 * Precedent - `ApprovalQueueSection`: the empty and loading states are silent, a failure is visible with a retry.
 * The block stands FIRST in the drawer: returned work is the most urgent for the author. Resubmission is done on the sheet
 * page; after it the row disappears by itself (a live request on the server, the key is reset by `SheetActions`).
 * The name and the reason are escaped React text (the reason is written by another person, may be multi-line).
 */
export function ReturnedSheetsSection({
  opened,
  onNavigate,
}: {
  readonly opened: boolean;
  /** Navigation to a sheet: the drawer closes, otherwise it stays over the document. */
  readonly onNavigate?: () => void;
}): JSX.Element | null {
  const query = useReturnedSheets(opened);

  if (query.error !== null) {
    return (
      <Text size="sm" c="dimmed" mb="md" data-testid="my-tasks-returned-error">
        {t('myTasks.returned.error')}{' '}
        <Anchor component="button" type="button" size="sm" onClick={() => void query.refetch()}>
          {t('common.retry')}
        </Anchor>
      </Text>
    );
  }
  const items = returnedSheetItems(query.data);
  if (items.length === 0) return null;

  return (
    <MyTasksSection
      id="my-tasks-returned"
      title={t('myTasks.returned.title')}
      count={`${String(items.length)}${query.hasNextPage ? '+' : ''}`}
    >
      {items.map((item) => (
        <ReturnedRow key={`${String(item.documentId)}:${String(item.sheetDefId)}:${String(item.periodKey)}`} item={item} onNavigate={onNavigate} />
      ))}
      {query.hasNextPage && (
        <Button
          variant="subtle"
          size="xs"
          loading={query.isFetchingNextPage}
          onClick={() => void query.fetchNextPage()}
          data-testid="my-tasks-returned-more"
        >
          {t('myTasks.returned.more')}
        </Button>
      )}
    </MyTasksSection>
  );
}

function ReturnedRow({
  item,
  onNavigate,
}: {
  readonly item: ReturnedSheetItem;
  readonly onNavigate: (() => void) | undefined;
}): JSX.Element {
  const [expanded, setExpanded] = useState(false);
  const periodName = useProjectPeriodName();
  const documentTitle = localized(item.documentNameL10n) || item.documentKey;
  const sheetTitle = localized(item.sheetNameL10n) || item.sheetCode;
  const long = item.reason.length > ReasonClampChars || item.reason.split('\n').length > ReasonClampLines;
  const reasonId = `my-tasks-returned-reason-${String(item.documentId)}-${String(item.sheetDefId)}-${String(item.periodKey)}`;

  return (
    <Card withBorder padding="xs" data-returned-document={item.documentId} data-returned-sheet={item.sheetCode}>
      <Stack gap="xs">
        <div>
          <Text size="sm" fw={500}>
            {documentTitle} · {sheetTitle}
          </Text>
          <Text size="xs" c="dimmed">
            {item.projectCode} · {periodName(item.periodKey, item)}
          </Text>
          <Text size="xs" c="dimmed">
            {item.returnedByDisplayName === null
              ? t('myTasks.returned.returnedAt', { date: formatDateTime(item.returnedAt) })
              : t('myTasks.returned.returnedBy', {
                  name: item.returnedByDisplayName,
                  date: formatDateTime(item.returnedAt),
                })}
          </Text>
        </div>
        {item.reason.length > 0 && (
          <div>
            <Text size="xs" fw={500}>
              {t('myTasks.returned.reason')}
            </Text>
            <Text
              id={reasonId}
              size="sm"
              style={{ whiteSpace: 'pre-line', overflowWrap: 'anywhere' }}
              {...(long && !expanded ? { lineClamp: ReasonClampLines } : {})}
              data-returned-reason
            >
              {item.reason}
            </Text>
            {long && (
              <Anchor
                component="button"
                type="button"
                size="xs"
                aria-expanded={expanded}
                aria-controls={reasonId}
                onClick={() => setExpanded((value) => !value)}
                data-action="toggle-reason"
              >
                {expanded ? t('myTasks.returned.reasonLess') : t('myTasks.returned.reasonMore')}
              </Anchor>
            )}
          </div>
        )}
        <Group justify="flex-end">
          <Anchor component={Link} // The month goes along: a "year" document would otherwise open on another one, without the reason.
            to={approvalQueueHref(item, { decide: true })} size="sm" data-action="open-returned" onClick={onNavigate}>
            {t('myTasks.returned.open')}
          </Anchor>
        </Group>
      </Stack>
    </Card>
  );
}

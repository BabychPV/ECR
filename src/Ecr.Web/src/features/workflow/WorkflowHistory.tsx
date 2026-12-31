import { useState, type JSX } from 'react';
import { Button, Group, Stack, Text, Title } from '@mantine/core';
import { skipToken, useQuery } from '@tanstack/react-query';
import type { components } from '@/api/schema';
import { sheetTabKey } from '@/features/documents/sheetCopies/sheetCopyTypes';
import { groupBySheet } from '@/features/documents/sheetCopies/sheetGroups';
import { useWorkflowHistory, type WorkflowEvent } from '@/features/workflow/api';
import { approvalReasonText } from '@/features/workflow/outOfDate';
import { countsSourceValues, sourceRefreshText } from '@/features/workflow/sourceRefresh';
import { usePeriodName } from '@/features/documents/documentPeriod';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';

type SheetNameOf = (event: WorkflowEvent) => string;

/**
 * The names of the sheets as the document page shows them, taken from the tables it has already read (no request of its own).
 * Without them - the code.
 */
function useSheetNames(documentId: number, periodKey: number): SheetNameOf {
  const tables = useQuery<components['schemas']['DocumentTableDto'][]>({
    queryKey: ['document-tables', documentId, periodKey],
    queryFn: skipToken,
  });
  const groups = tables.data === undefined ? [] : groupBySheet(tables.data);

  return (event) =>
    (
      groups.find((group) => group.key === sheetTabKey(event.sheetCode, event.sheetCopyId ?? null)) ??
      groups.find((group) => group.code === event.sheetCode)
    )?.name ?? event.sheetCode;
}

/**
 * What was done, in words. Every key is written out so the catalogue guard sees it; an action a newer server adds is shown by
 * its code.
 */
function actionLabel(action: string): string {
  switch (action) {
    case 'Submit':
      return t('workflow.historyAction.Submit');
    case 'Approve':
      return t('workflow.historyAction.Approve');
    case 'ApproveStep':
      return t('workflow.historyAction.ApproveStep');
    case 'Reject':
      return t('workflow.historyAction.Reject');
    case 'Reopen':
      return t('workflow.historyAction.Reopen');
    case 'Recall':
      return t('workflow.historyAction.Recall');
    case 'SourceRefreshed':
      return t('workflow.historyAction.SourceRefreshed');
    case 'WaitingValuesDecided':
      return t('workflow.historyAction.WaitingValuesDecided');
    default:
      return action;
  }
}

/** One row of the transition log. */
function EventRow({ event, sheetName }: { event: WorkflowEvent; sheetName: SheetNameOf }): JSX.Element {
  const periodName = usePeriodName();

  return (
    <Group gap="xs" role="listitem" data-testid="workflow-history-event">
      <Text size="sm" c="dimmed">
        <Timestamp value={event.at} />
      </Text>
      <Text size="sm" fw={600}>
        {sheetName(event)}
      </Text>
      {/* The states alone don't say what was done: a return to work reads as "Approved, then Draft". */}
      <Text size="sm" data-testid="workflow-history-action">
        {actionLabel(event.action)}
      </Text>
      <StatusBadge kind="sheet" state={event.fromState} quiet />
      <StatusBadge kind="sheet" state={event.toState} />
      <Text size="sm">
        {event.inPlaceOfDisplayName == null
          ? event.byDisplayName
          : t('standIn.history', { name: event.byDisplayName, owner: event.inPlaceOfDisplayName })}
      </Text>
      {event.stepOrdinal !== null && (
        <Text size="sm" c="dimmed">
          {t('workflow.historyStep', { step: event.stepOrdinal })}
        </Text>
      )}
      {/* D-440: four eyes cancelled, but self-approval remains visible in the log. */}
      {event.approvedBySubmitter && (
        <Text size="sm" c="dimmed" data-testid="workflow-history-approved-by-submitter">
          {t('workflow.historyApprovedBySubmitter')}
        </Text>
      )}
      {event.reason !== null && (
        <Text size="sm" style={{ whiteSpace: 'pre-line', overflowWrap: 'anywhere' }}>
          {countsSourceValues(event.action) ? sourceRefreshText(event.reason) : approvalReasonText(event.reason, periodName)}
        </Text>
      )}
    </Group>
  );
}

/**
 * ✎ LAND-YEAR L7b: year events grouped by month (the event `periodKey`): heading — month name, newest month first.
 * An event without `periodKey` (older server) — in the `null` group at the end, without a month heading.
 */
export function groupEventsByMonth(events: readonly WorkflowEvent[]): { periodKey: number | null; events: WorkflowEvent[] }[] {
  const groups = new Map<number | null, WorkflowEvent[]>();
  for (const event of events) {
    const key = event.periodKey ?? null;
    const group = groups.get(key);
    if (group === undefined) groups.set(key, [event]);
    else group.push(event);
  }

  return [...groups.entries()]
    .sort(([a], [b]) => (a === null ? 1 : b === null ? -1 : b - a))
    .map(([periodKey, grouped]) => ({ periodKey, events: grouped }));
}

function YearHistory({ events, sheetName }: { events: readonly WorkflowEvent[]; sheetName: SheetNameOf }): JSX.Element {
  const periodName = usePeriodName();

  return (
    <Stack gap="sm" data-testid="workflow-history-year">
      {groupEventsByMonth(events).map((group) => (
        <section
          key={group.periodKey ?? 'none'}
          aria-label={group.periodKey === null ? t('workflow.history') : periodName(group.periodKey)}
          data-workflow-history-month={group.periodKey ?? ''}
        >
          {group.periodKey !== null && (
            <Title order={3} size="sm" mb="xs">
              {periodName(group.periodKey)}
            </Title>
          )}
          <Stack gap="xs" role="list">
            {group.events.map((event, index) => (
              <EventRow key={index} event={event} sheetName={sheetName} />
            ))}
          </Stack>
        </section>
      ))}
    </Stack>
  );
}

/** Whose history to show. */
export interface WorkflowHistoryProps {
  /** Document. */
  documentId: number;

  /** Period: approval state exists separately for each (`R-A6`). */
  periodKey: number;

  /**
   * Display inside the "More → History" dialog (the mockup has no separate block on
   * the page): without a toggle button, expanded at once; an empty log —
   * as text, because a dialog without content would read as an error.
   */
  embedded?: boolean;

  /**
   * ✎ LAND-YEAR L7b (item 8 of the plan): a "year" document (`YearWithMonthColumns`) — submission and approval go by month, while
   * the log of one period showed only the anchor. `year` — events of all months of the year (`?year=true`), grouped by month
   * (newest month first, within — as the server returned, newest first). Not set — one period, as before.
   */
  year?: boolean;
}

/**
 * Who submitted, approved, rejected or returned sheets, and when (`BE-11b`).
 *
 * ⚠ Collapsed by default, and the request goes ONLY after expanding: the document
 * page already makes four requests on opening, and the history is read by one in
 * those who opened it.
 *
 * ⛔ An empty history — the block is not drawn AT ALL (together with the button).
 * `wf.ApprovalEvent` starts empty, and for a document older than the
 * migration an empty list under the "History" heading would read as "nobody
 * submitted anything" — and that is untrue. One can know it is empty only
 * by asking, so until the first expansion the button is always there.
 */
export function WorkflowHistory({ documentId, periodKey, embedded = false, year = false }: WorkflowHistoryProps): JSX.Element | null {
  const [toggled, setOpened] = useState(false);
  const opened = embedded || toggled;
  const history = useWorkflowHistory(documentId, periodKey, opened, null, year);
  const sheetName = useSheetNames(documentId, periodKey);

  if (history.data?.length === 0) {
    return embedded ? (
      <Text size="sm" c="dimmed" data-testid="workflow-history-empty">
        {t('state.emptyTitle')}
      </Text>
    ) : null;
  }

  return (
    <Stack gap="xs" align="flex-start" data-testid="workflow-history">
      {!embedded && (
        <Button
          variant="subtle"
          aria-expanded={opened}
          loading={opened && history.isPending}
          onClick={() => setOpened((value) => !value)}
        >
          {t('workflow.history')}
        </Button>
      )}

      {opened && history.error !== null && (
        <ErrorAlert error={history.error} onRetry={() => void history.refetch()} />
      )}

      {opened && history.data !== undefined && year && <YearHistory events={history.data} sheetName={sheetName} />}

      {opened && history.data !== undefined && !year && (
        <Stack gap="xs" role="list">
          {history.data.map((event, index) => (
            // ⚠ The event has no identifier of its own; the list is only read and
            // replaced wholesale, so the position is an honest key.
            <EventRow key={index} event={event} sheetName={sheetName} />
          ))}
        </Stack>
      )}
    </Stack>
  );
}

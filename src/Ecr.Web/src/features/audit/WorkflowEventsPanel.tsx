import { useMemo, type JSX } from 'react';
import { Badge, Select, Table, Text } from '@mantine/core';
import {
  fetchWorkflowExport,
  workflowEventsQuery,
  type WorkflowEventPage,
} from '@/features/audit/api';
import { useWorkflowEventPages } from '@/features/audit/journalPages';
import { InfiniteListFooter } from '@/features/common/infiniteList/InfiniteListFooter';
import { mergePages } from '@/features/common/infiniteList/mergePages';
import { AuditExportButton } from '@/features/audit/AuditExportButton';
import { useAuditSort } from '@/features/audit/auditSort';
import { authorName, useAuthorOptions } from '@/features/audit/authorOptions';
import { SortableTh } from '@/features/audit/SortableTh';
import { FilterHints, FilterRow, readerOnlyDescription } from '@/shared/ui/FilterBar';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { AuditChangedAt } from './AuditChangedAt';
import { useDebouncedFilter } from '@/shared/ui/useDebouncedFilter';
import { useUrlNumber, useUrlState } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';
import { formatPeriodKey } from '@/shared/format';
import { approvalReasonText } from '@/features/workflow/outOfDate';
import { countsSourceValues, sourceRefreshText } from '@/features/workflow/sourceRefresh';
import { humanizeIdentifier } from './auditLabels';
import './auditTable.css';

/** Approval journal actions — the same values that `wf.ApprovalEvent.Action` writes. */
const WorkflowActions = ['Submit', 'Approve', 'ApproveStep', 'Reject', 'Reopen', 'Recall', 'SourceRefreshed', 'WaitingValuesDecided'] as const;

/** Comment length in a cell: the rest is in `title` (full text) and in the CSV. */
export const CommentCellMaxChars = 140;

/** The action in words in the interface language; a new action not yet in the catalog — a readable form of the identifier. */
export function workflowActionLabel(action: string): string {
  // Literals, not key assembly: the catalog guard sees every key (EndpointCoverageTests).
  switch (action) {
    case 'Submit':
      return t('audit.workflowAction.Submit');
    case 'Approve':
      return t('audit.workflowAction.Approve');
    case 'ApproveStep':
      return t('audit.workflowAction.ApproveStep');
    case 'Reject':
      return t('audit.workflowAction.Reject');
    case 'Reopen':
      return t('audit.workflowAction.Reopen');
    case 'Recall':
      return t('audit.workflowAction.Recall');
    case 'SourceRefreshed':
      return t('workflow.eventAction.SourceRefreshed');
    case 'WaitingValuesDecided':
      return t('workflow.eventAction.WaitingValuesDecided');
    default:
      return humanizeIdentifier(action);
  }
}

/** The comment of a person; for source data after the submission — what came, in words. */
function commentText(event: WorkflowEventPage['items'][number]): string | null {
  return countsSourceValues(event.action) ? sourceRefreshText(event.comment) : event.comment == null ? null : approvalReasonText(event.comment);
}

/** Comment for a cell: plain text truncated with «…»; the full one is in `title`. */
export function clippedComment(comment: string): string {
  return comment.length > CommentCellMaxChars ? `${comment.slice(0, CommentCellMaxChars)}…` : comment;
}

/**
 * Sheet approval events journal (`wf.ApprovalEvent`) — the fourth tab of the audit screen: submission, approval,
 * rejection, return, withdrawal — with comment, author, time and sheet/period.
 *
 * ⚠ Structure — as in `SecurityEventsPanel`: the window comes from the page, the order is the shared `?sort=`, the cursor is reset
 * together with the applied filter. The comment is PLAIN TEXT (React escapes; no HTML), a long one is truncated.
 */
export function WorkflowEventsPanel({ from, to }: { from: string; to: string }): JSX.Element {
  const [action, setAction] = useUrlState('action');
  const [changedBy, setChangedBy] = useUrlNumber('changedBy');
  const appliedAction = useDebouncedFilter(action);
  const appliedChangedBy = useDebouncedFilter(changedBy);
  const [sort, setSort] = useAuditSort();

  const applied = { from, to, action: appliedAction, changedByUserId: appliedChangedBy, sort, limit: 100 };
  // ✎ W-3f: the cursor is a `useInfiniteQuery` page parameter; the key is the applied filter without the cursor.
  const listKey = workflowEventsQuery(applied);
  const events = useWorkflowEventPages(applied);
  const eventPage = useMemo(() => mergePages(events.data?.pages), [events.data]);
  const authored = useMemo(
    () =>
      (eventPage?.items ?? [])
        .filter((e) => e.changedByUserId !== null)
        .map((e) => ({ changedByUserId: e.changedByUserId ?? 0, changedByDisplayName: e.changedByDisplayName })),
    [eventPage],
  );
  const authorOptions = useAuthorOptions(authored, changedBy);

  return (
    <>
      <FilterRow mb="xs" data-audit-filter-row="workflow">
        <Select
          size="xs"
          miw={200}
          clearable
          label={t('audit.action')}
          // ✎ P-1124-4: it was «Anyone» (author key) above the actions list.
          placeholder={t('audit.actionAny')}
          data={WorkflowActions.map((value) => ({ value, label: workflowActionLabel(value) }))}
          value={action}
          onChange={(value) => {
            setAction(value);
          }}
        />
        <Select
          size="xs"
          miw={180}
          searchable
          clearable
          label={t('audit.author')}
          description={t('audit.authorHint')}
          styles={readerOnlyDescription}
          placeholder={t('audit.authorAny')}
          nothingFoundMessage={t('audit.filterNothing')}
          data={authorOptions}
          value={changedBy === null ? null : String(changedBy)}
          onChange={(value) => {
            setChangedBy(value === null ? null : Number(value));
          }}
        />
      </FilterRow>

      <FilterHints texts={[t('audit.authorHint')]} />

      <AuditExportButton
        tab="workflow"
        from={from}
        to={to}
        fallbackName="audit-workflow.csv"
        load={() => fetchWorkflowExport(applied)}
      />

      <AsyncBoundary<WorkflowEventPage>
        isPending={events.isPending}
        error={events.isFetchNextPageError ? null : events.error}
        data={eventPage}
        isEmpty={(page) => page.items.length === 0}
        emptyTitle={t('audit.workflowEmpty')}
        emptyHint={t('audit.emptyHint')}
        skeleton="table"
        onRetry={() => void events.refetch()}
      >
        {(page) => (
          <>
            <Table striped className="ecr-sticky-head ecr-audit-table" aria-label={t('audit.viewWorkflow')}>
              <Table.Thead>
                <Table.Tr>
                  <SortableTh label={t('audit.when')} column="time" sort={sort} onSort={setSort} />
                  <SortableTh label={t('audit.who')} column="user" sort={sort} onSort={setSort} />
                  <Table.Th>{t('audit.action')}</Table.Th>
                  <Table.Th>{t('audit.documentCell')}</Table.Th>
                  <Table.Th>{t('audit.comment')}</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {page.items.map((event, index) => (
                  <Table.Tr key={`${event.changedAt}:${event.documentId}:${event.sheetDefId}:${index}`}>
                    <Table.Td data-audit-time-cell="">
                      {/* ✎ P-1124-4: the reader's local time, 24 h, on one line. */}
                      <AuditChangedAt value={event.changedAt} />
                    </Table.Td>
                    {/* A system transition (no author) — «System»; a deleted user — «user #id». */}
                    <Table.Td
                      title={event.changedByUserId === null ? undefined : `#${String(event.changedByUserId)}`}
                      data-audit-author=""
                    >
                      {event.changedByUserId === null
                        ? t('audit.systemActor')
                        : authorName({
                            changedByUserId: event.changedByUserId,
                            changedByDisplayName: event.changedByDisplayName,
                          })}
                      {event.inPlaceOfDisplayName == null ? null : (
                        <Text size="xs" c="var(--ecr-muted)">
                          {t('standIn.auditInPlace', { owner: event.inPlaceOfDisplayName })}
                        </Text>
                      )}
                    </Table.Td>
                    <Table.Td title={event.action}>
                      <Badge size="sm" variant="light" color={event.action === 'Reject' ? 'statusWarning' : 'brand'}>
                        {workflowActionLabel(event.action)}
                      </Badge>
                      <Text size="xs" c="var(--ecr-muted)">
                        {event.fromStatus} → {event.toStatus}
                      </Text>
                    </Table.Td>
                    <Table.Td title={`#${String(event.documentId)} · #${String(event.sheetDefId)}`}>
                      <Text size="sm">
                        {event.documentBusinessKey ?? t('audit.documentGone', { id: event.documentId })}
                        {' · '}
                        {event.sheetCode ?? `#${String(event.sheetDefId)}`}
                      </Text>
                      <Text size="xs" c="var(--ecr-muted)" title={String(event.periodKey)}>
                        {formatPeriodKey(event.periodKey, event.periodKind ?? undefined) || String(event.periodKey)}
                      </Text>
                    </Table.Td>
                    <Table.Td title={commentText(event) ?? undefined} data-audit-comment="">
                      {commentText(event) === null ? (
                        '—'
                      ) : (
                        <Text size="sm" style={{ wordBreak: 'break-word' }}>
                          {clippedComment(commentText(event) ?? '')}
                        </Text>
                      )}
                    </Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>

            {/* ✎ W-3f: pages are APPENDED by scrolling (`InfiniteListFooter`). */}
            <InfiniteListFooter key={listKey} pager={events} shown={page.items.length} total={page.totalCount} />
          </>
        )}
      </AsyncBoundary>
    </>
  );
}

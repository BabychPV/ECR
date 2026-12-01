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
import { humanizeIdentifier } from './auditLabels';
import './auditTable.css';

/** Дії журналу погодження — ті самі значення, що пише `wf.ApprovalEvent.Action`. */
const WorkflowActions = ['Submit', 'Approve', 'ApproveStep', 'Reject', 'Reopen', 'Recall'] as const;

/** Довжина коментаря в клітинці: решта — в `title` (повний текст) і в CSV. */
export const CommentCellMaxChars = 140;

/** Дія словом мовою інтерфейсу; нова дія, якої ще немає в каталозі, — читабельна форма ідентифікатора. */
export function workflowActionLabel(action: string): string {
  // Літерали, а не збирання ключа: сторож каталогу бачить кожен ключ (EndpointCoverageTests).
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
    default:
      return humanizeIdentifier(action);
  }
}

/** Коментар для клітинки: звичайний текст, обрізаний з «…»; повний — у `title`. */
export function clippedComment(comment: string): string {
  return comment.length > CommentCellMaxChars ? `${comment.slice(0, CommentCellMaxChars)}…` : comment;
}

/**
 * Журнал подій погодження аркушів (`wf.ApprovalEvent`) — четверта вкладка екрана аудиту: подання, затвердження,
 * відхилення, повернення, відкликання — з коментарем, автором, часом і аркушем/періодом.
 *
 * ⚠ Будова — як у `SecurityEventsPanel`: вікно приходить від сторінки, порядок — спільний `?sort=`, курсор скидається
 * разом із застосованим фільтром. Коментар — ЗВИЧАЙНИЙ ТЕКСТ (React екранує; жодного HTML), довгий — обрізається.
 */
export function WorkflowEventsPanel({ from, to }: { from: string; to: string }): JSX.Element {
  const [action, setAction] = useUrlState('action');
  const [changedBy, setChangedBy] = useUrlNumber('changedBy');
  const appliedAction = useDebouncedFilter(action);
  const appliedChangedBy = useDebouncedFilter(changedBy);
  const [sort, setSort] = useAuditSort();

  const applied = { from, to, action: appliedAction, changedByUserId: appliedChangedBy, sort, limit: 100 };
  // ✎ W-3f: курсор — параметр сторінки `useInfiniteQuery`; ключ — застосований фільтр без курсора.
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
          // ✎ P-1124-4: було «Anyone» (ключ автора) над переліком дій.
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
                      {/* ✎ P-1124-4: місцевий час читача, 24 год, одним рядком. */}
                      <AuditChangedAt value={event.changedAt} />
                    </Table.Td>
                    {/* Системний перехід (автора немає) — «Система»; видалений користувач — «користувач #id». */}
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
                        {formatPeriodKey(event.periodKey) || String(event.periodKey)}
                      </Text>
                    </Table.Td>
                    <Table.Td title={event.comment ?? undefined} data-audit-comment="">
                      {event.comment === null || event.comment === undefined ? (
                        '—'
                      ) : (
                        <Text size="sm" style={{ wordBreak: 'break-word' }}>
                          {clippedComment(event.comment)}
                        </Text>
                      )}
                    </Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>

            {/* ✎ W-3f: сторінки ДОПИСУЮТЬСЯ прокруткою (`InfiniteListFooter`). */}
            <InfiniteListFooter key={listKey} pager={events} shown={page.items.length} total={page.totalCount} />
          </>
        )}
      </AsyncBoundary>
    </>
  );
}

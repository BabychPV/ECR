import { useMemo, type JSX } from 'react';
import { Select, Stack, Table, Text } from '@mantine/core';
import {
  fetchSecurityExport,
  securityEventsQuery,
  useSecurityEventTypes,
  type SecurityEventPage,
} from '@/features/audit/api';
import { useSecurityEventPages } from '@/features/audit/journalPages';
import { InfiniteListFooter } from '@/features/common/infiniteList/InfiniteListFooter';
import { mergePages } from '@/features/common/infiniteList/mergePages';
import { AuditExportButton } from '@/features/audit/AuditExportButton';
import { authorName, useAuthorOptions } from '@/features/audit/authorOptions';
import { useAuditSort } from '@/features/audit/auditSort';
import { SortableTh } from '@/features/audit/SortableTh';
import { FilterHints, FilterRow, readerOnlyDescription } from '@/shared/ui/FilterBar';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { useDebouncedFilter } from '@/shared/ui/useDebouncedFilter';
import { useUrlNumber, useUrlState } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';
import { securityEventLabel } from './auditLabels';
import { auditDetails } from './auditDetails';
import { AuditChangedAt } from './AuditChangedAt';
import './auditTable.css';

/**
 * «Details» of an event: readable text on the first line, technical identifiers (job, GUID) on the second, muted
 * (✎ P-1124-4); the full JSON is in the tooltip.
 */
function SecurityDetails({ raw }: { raw: string | null | undefined }): JSX.Element {
  const view = auditDetails(raw);

  return (
    <>
      {/* ✎ debt-1109 x10: readable pairs instead of raw JSON; the exact value is in the tooltip. */}
      {/* ✎ AC-3 (C-10): a «name — value» list with names in words, not a `key: value · key: value` string. */}
      {view.pairs.length === 0 ? (
        <Text size="xs" style={{ overflowWrap: 'anywhere' }} title={raw ?? undefined} data-audit-details="">
          {view.text}
        </Text>
      ) : (
        <Stack gap="xs" title={raw ?? undefined} data-audit-details="" data-audit-details-list="">
          {view.pairs.map((pair, index) => (
            <Text key={`${pair.name}:${String(index)}`} size="xs" style={{ overflowWrap: 'anywhere' }} data-audit-detail-row="">
              <Text span size="xs" c="var(--ecr-muted)">
                {pair.name}:{' '}
              </Text>
              {pair.value}
            </Text>
          ))}
        </Stack>
      )}
      {view.technical.length > 0 && (
        <Text size="xs" ff="monospace" c="var(--ecr-muted)" data-audit-technical="">
          {view.technical.join(' · ')}
        </Text>
      )}
    </>
  );
}

/**
 * Security events journal (ФВ-5.24, ФВ-6.11) — the third tab of the audit screen: changes of rights and roles and
 * access denials (`AccessDenied`). Before this the events lay in `aud.SecurityEvent` without a reader.
 *
 * ⚠ Structure — as in `StructureChangesPanel`: the window comes from the page (one date field for all
 * tabs), the panel gets a `key` from the window, so changing the dates resets the cursor by remounting.
 */
export function SecurityEventsPanel({ from, to }: { from: string; to: string }): JSX.Element {
  const [eventType, setEventType] = useUrlState('eventType');
  const [changedBy, setChangedBy] = useUrlNumber('changedBy');

  // ✎ P-1124-4: event type — a SELECT (discrete value, no pause), author — also a select.
  const appliedChangedBy = useDebouncedFilter(changedBy);
  const [sort, setSort] = useAuditSort();

  const applied = { from, to, eventType, changedByUserId: appliedChangedBy, sort, limit: 100 };
  // ✎ W-3d: the cursor is a `useInfiniteQuery` page parameter; the key is the applied filter without the cursor.
  const listKey = securityEventsQuery(applied);
  const events = useSecurityEventPages(applied);
  const eventPage = useMemo(() => mergePages(events.data?.pages), [events.data]);
  const authorOptions = useAuthorOptions(eventPage?.items, changedBy);
  const eventTypes = useSecurityEventTypes(from, to);
  const eventTypeOptions = useMemo(() => {
    const codes = new Set(Array.isArray(eventTypes.data) ? eventTypes.data : []);
    for (const item of eventPage?.items ?? []) codes.add(item.eventType);
    // The selected type always stays in the list — otherwise the field would show emptiness under an active filter.
    if (eventType !== null && eventType !== '') codes.add(eventType);

    return [...codes]
      .map((value) => ({ value, label: securityEventLabel(value) }))
      .sort((a, b) => a.label.localeCompare(b.label));
  }, [eventTypes.data, eventPage, eventType]);

  return (
    <>
      <FilterRow mb="xs" data-audit-filter-row="security">
        {/* ⛔ It was: free text with an exact match of the CODE (`AccessDenied`) on the server — «Access denied» or «access»
            gave an empty journal. Now — the types present in the window (`/audit/security/event-types`), with labels in the
            interface language; the value is the server code. */}
        <Select
          size="xs"
          miw={220}
          searchable
          clearable
          label={t('audit.eventType')}
          placeholder={t('audit.eventTypeAny')}
          nothingFoundMessage={t('audit.filterNothing')}
          data={eventTypeOptions}
          value={eventType === '' ? null : eventType}
          onChange={(value) => {
            setEventType(value);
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
        tab="security"
        from={from}
        to={to}
        fallbackName="audit-security.csv"
        load={() => fetchSecurityExport(applied)}
      />

      <AsyncBoundary<SecurityEventPage>
        isPending={events.isPending}
        error={events.isFetchNextPageError ? null : events.error}
        data={eventPage}
        isEmpty={(page) => page.items.length === 0}
        emptyTitle={t('audit.securityEmpty')}
        emptyHint={t('audit.emptyHint')}
        skeleton="table"
        onRetry={() => void events.refetch()}
      >
        {(page) => (
          <>
            <Table striped className="ecr-sticky-head ecr-audit-table">
              <Table.Thead>
                <Table.Tr>
                  <SortableTh label={t('audit.when')} column="time" sort={sort} onSort={setSort} />
                  <SortableTh label={t('audit.who')} column="user" sort={sort} onSort={setSort} />
                  <Table.Th>{t('audit.eventType')}</Table.Th>
                  <Table.Th>{t('audit.details')}</Table.Th>
                  <Table.Th>{t('audit.correlation')}</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {page.items.map((event, index) => (
                  <Table.Tr key={`${event.changedAt}:${event.eventType}:${index}`}>
                    <Table.Td data-audit-time-cell="">
                      {/* ✎ P-1124-4: the reader's local time; the site time (`siteTimeZoneId`) is in the tooltip. */}
                      <AuditChangedAt value={event.changedAt} zone={event.siteTimeZoneId} />
                    </Table.Td>
                    {/* `R-18`: name from the server; the number is in the tooltip. */}
                    <Table.Td title={`#${String(event.changedByUserId)}`} data-audit-author="">
                      {authorName(event)}
                    </Table.Td>
                    <Table.Td title={event.eventType} data-audit-event-type={event.eventType}>
                      {securityEventLabel(event.eventType)}
                    </Table.Td>
                    <Table.Td>
                      <SecurityDetails raw={event.detailsJson} />
                    </Table.Td>
                    <Table.Td>
                      <Text size="xs" ff="monospace" c="var(--ecr-muted)" data-audit-technical="">
                        {event.correlationId ?? '—'}
                      </Text>
                    </Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>

            {/* ✎ W-3d: pages are APPENDED by scrolling (`InfiniteListFooter`). */}
            <InfiniteListFooter key={listKey} pager={events} shown={page.items.length} total={page.totalCount} />
          </>
        )}
      </AsyncBoundary>
    </>
  );
}

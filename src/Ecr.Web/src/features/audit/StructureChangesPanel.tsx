import { useMemo, type JSX } from 'react';
import { Select, Table, Text } from '@mantine/core';
import { structureChangesQuery, useStructureEntityTypes, type StructureChangePage } from '@/features/audit/api';
import { useStructureChangePages } from '@/features/audit/journalPages';
import { InfiniteListFooter } from '@/features/common/infiniteList/InfiniteListFooter';
import { mergePages } from '@/features/common/infiniteList/mergePages';
import { authorName, useAuthorOptions } from '@/features/audit/authorOptions';
import { useAuditSort } from '@/features/audit/auditSort';
import { SortableTh } from '@/features/audit/SortableTh';
import { FilterHints, FilterRow, readerOnlyDescription } from '@/shared/ui/FilterBar';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { useDebouncedFilter } from '@/shared/ui/useDebouncedFilter';
import { useUrlNumber, useUrlState } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';
import { entityTypeLabel, operationLabel } from './auditLabels';
import { structureChangeReasonText, structureChangeReasonZone } from './structureChangeReason';
import { AuditChangedAt } from './AuditChangedAt';
import './auditTable.css';

/**
 * Structure changes journal (`BE-16`) — the second tab of the audit screen.
 *
 * ⛔ The window comes from OUTSIDE, from the page: it is the same date field as in the cell
 * journal. Two date pairs on one screen would diverge on the first day, and a person
 * would compare «number changes over a week» with «structure changes over a month».
 *
 * ⚠ The page gives the panel a `key` from the window, so changing the dates resets the cursor
 * by remounting: the cursor marks a position in a SPECIFIC result set.
 */
export function StructureChangesPanel({ from, to }: { from: string; to: string }): JSX.Element {
  const [entityType, setEntityType] = useUrlState('entityType');
  const [changedBy, setChangedBy] = useUrlNumber('changedBy');

  // ✎ P-1124-4: entity type — a SELECT (discrete value, no pause); author — as in the cell journal.
  const appliedChangedBy = useDebouncedFilter(changedBy);
  const [sort, setSort] = useAuditSort();

  const applied = {
    from,
    to,
    entityType,
    changedByUserId: appliedChangedBy,
    sort,
    limit: 100,
  };
  // ✎ W-3e: the cursor is a `useInfiniteQuery` page parameter; the key is the applied (deferred) filter without the cursor.
  const listKey = structureChangesQuery(applied);
  const changes = useStructureChangePages(applied);
  const changePage = useMemo(() => mergePages(changes.data?.pages), [changes.data]);
  const authorOptions = useAuthorOptions(changePage?.items, changedBy);
  const entityTypes = useStructureEntityTypes(from, to);
  const entityTypeOptions = useMemo(() => {
    const codes = new Set(Array.isArray(entityTypes.data) ? entityTypes.data : []);
    for (const item of changePage?.items ?? []) codes.add(item.entityType);
    if (entityType !== null && entityType !== '') codes.add(entityType);

    return [...codes]
      .map((value) => ({ value, label: entityTypeLabel(value) }))
      .sort((a, b) => a.label.localeCompare(b.label));
  }, [entityTypes.data, changePage, entityType]);

  return (
    <>
      <FilterRow mb="xs" data-audit-filter-row="structure">
        {/* ⛔ It was: free text with an exact match of the CODE (`cfg.RegistryDef`) on the server. Now — the types present in the window,
            with labels in the interface language; the value is the server code. */}
        <Select
          size="xs"
          miw={200}
          searchable
          clearable
          label={t('audit.entityType')}
          placeholder={t('audit.entityTypeAny')}
          nothingFoundMessage={t('audit.filterNothing')}
          data={entityTypeOptions}
          value={entityType === '' ? null : entityType}
          onChange={(value) => {
            setEntityType(value);
          }}
        />
        {/* ⛔ `R-18`: author — a select by name, not by the `UserId` number. */}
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

      {/* ⚠ `U-21`: the same row structure as in the cell journal — see `FilterHints`. */}
      <FilterHints texts={[t('audit.authorHint')]} />

      <AsyncBoundary<StructureChangePage>
        isPending={changes.isPending}
        error={changes.isFetchNextPageError ? null : changes.error}
        data={changePage}
        isEmpty={(page) => page.items.length === 0}
        emptyTitle={t('audit.structureEmpty')}
        emptyHint={t('audit.emptyHint')}
        skeleton="table"
        onRetry={() => void changes.refetch()}
      >
        {(page) => (
          <>
            <Table striped className="ecr-sticky-head ecr-audit-table" aria-label={t('audit.viewStructure')}>
              <Table.Thead>
                <Table.Tr>
                  <SortableTh label={t('audit.when')} column="time" sort={sort} onSort={setSort} />
                  <SortableTh label={t('audit.who')} column="user" sort={sort} onSort={setSort} />
                  <Table.Th>{t('audit.entity')}</Table.Th>
                  <Table.Th>{t('audit.operation')}</Table.Th>
                  <Table.Th>{t('audit.reason')}</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {page.items.map((change, index) => (
                  <Table.Tr key={`${change.changedAt}:${change.entityType}:${change.entityId}:${index}`}>
                    {/* ⛔ The last of seventeen places where a date from the server
                        was printed as a raw string. The same argument as in
                        the cell journal (`AuditPage`): the journal is evidence, and evidence
                        must stay unambiguous. It is not violated —
                        the exact value stays in `dateTime`/`title`,
                        only what the eye sees becomes readable.
                        ⚠ The row `key` still takes the RAW `changedAt`: the key is for
                        React, not for the eye. */}
                    <Table.Td data-audit-time-cell="">
                      {/* ✎ P-1124-4: the reader's local time; the site zone from the «Reopen» envelope is in the tooltip. */}
                      <AuditChangedAt value={change.changedAt} zone={structureChangeReasonZone(change.changeReason)} />
                    </Table.Td>
                    {/* ⛔ `R-18`: name from the server; the number is in the tooltip. */}
                    <Table.Td title={`#${String(change.changedByUserId)}`} data-audit-author="">
                      {authorName(change)}
                    </Table.Td>
                    <Table.Td>
                      {/* A readable entity code (if the server determined it), the number on the second line: the journal is
                          evidence, the number stays available. A deleted entity — the number, as before. */}
                      <Text size="xs" title={`${change.entityType} #${String(change.entityId)}`}>
                        {entityTypeLabel(change.entityType)} · {change.entityLabel ?? change.entityId}
                      </Text>
                      {change.entityLabel !== null && change.entityLabel !== undefined && (
                        <Text size="xs" c="var(--ecr-muted)" ff="monospace" data-audit-entity-id="">
                          #{change.entityId}
                        </Text>
                      )}
                    </Table.Td>
                    <Table.Td title={change.operation}>{operationLabel(change.operation)}</Table.Td>
                    <Table.Td>
                      {change.changeReason === null ? '—' : structureChangeReasonText(change.changeReason)}
                    </Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>

            {/* ✎ W-3e: pages are APPENDED by scrolling (`InfiniteListFooter`). */}
            <InfiniteListFooter key={listKey} pager={changes} shown={page.items.length} total={page.totalCount} />
          </>
        )}
      </AsyncBoundary>
    </>
  );
}
